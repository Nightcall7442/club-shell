using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ClubShell.Agent.Games.Accounts;
using ClubShell.Agent.Users;
using ClubShell.Contracts.Games;

namespace ClubShell.Agent.Games.Saves;

/// <summary>One resolved <see cref="Game.SettingsPaths"/> entry.</summary>
/// <param name="Key">Stable id of the template (hash of its text), so editing the list never sends a file to another path.</param>
/// <param name="Path">Absolute file or directory path.</param>
/// <param name="Anchor">
/// The trusted directory the template was expanded from (the kiosk profile folder or the install path); nothing between
/// it and <paramref name="Path"/> may be a reparse point.
/// </param>
public readonly record struct SettingsTarget(string Key, string Path, string Anchor);

/// <summary>
/// The zip format of a player's game settings, platform-neutral (unit-tested on any OS). Entries are
/// <c>&lt;key&gt;/f/&lt;name&gt;</c> for a file template and <c>&lt;key&gt;/d/&lt;relative path&gt;</c> for a directory
/// template. The Agent runs as LocalSystem while these paths sit in folders the kiosk user controls, so every read,
/// write and delete there runs with the kiosk user's own rights (<see cref="IKioskFileAccess"/>): a player cannot point
/// the Agent at a file they could not open themselves. Reparse points (junctions, symlinks) between the trusted anchor
/// and the file are refused as well, so a bundle holds the game's settings and nothing else. Only the zip itself, in the
/// Agent's own folder, is opened by the Agent.
/// </summary>
public static class SettingsBundle
{
    private static readonly EnumerationOptions SafeEnumeration = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device,
        IgnoreInaccessible = true,
    };

    /// <summary>Stable key of a template: the first 10 hex chars of SHA-256 of its trimmed, lower-cased text.</summary>
    public static string KeyOf(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(template.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }

    /// <summary>
    /// Expands one template to every place it names on this PC; empty when it cannot be resolved. Tokens:
    /// <c>%LOCALAPPDATA%</c>, <c>%APPDATA%</c>, <c>%USERPROFILE%</c>, <c>%DOCUMENTS%</c> and <c>%SAVEDGAMES%</c> (the kiosk
    /// profile), <c>{installPath}</c> (the game's folder) and <c>{steamPath}</c> (the Steam client's folder; never the one
    /// the player's own registry names). One path segment may be <c>*</c> — any existing directory there (a Steam account
    /// under <c>userdata</c>): each match is its own target, keyed <c>&lt;key&gt;.&lt;hash of the match&gt;</c>. A template
    /// that is only an anchor, or that reaches a launcher's sign-in (<see cref="GameSettingsPaths.HoldsCredentials"/>), is
    /// never expanded (D-114).
    /// </summary>
    public static IReadOnlyList<SettingsTarget> ExpandAll(string template, Game game, IKioskProfilePaths profile, string? steamPath = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(profile);
        string t = template.Trim();
        if (t.Length == 0 || t.Contains('\0', StringComparison.Ordinal) || GameSettingsPaths.IsBareAnchor(t) || GameSettingsPaths.HoldsCredentials(t))
        {
            return [];
        }

        string? documents = string.IsNullOrWhiteSpace(profile.UserProfile) ? null : System.IO.Path.Combine(profile.UserProfile, "Documents");
        string? savedGames = string.IsNullOrWhiteSpace(profile.UserProfile) ? null : System.IO.Path.Combine(profile.UserProfile, "Saved Games");
        (string Token, string? Value, string? Anchor)[] anchors =
        [
            ("%LOCALAPPDATA%", profile.LocalAppData, profile.LocalAppData),
            ("%APPDATA%", profile.RoamingAppData, profile.RoamingAppData),
            ("%USERPROFILE%", profile.UserProfile, profile.UserProfile),
            ("%DOCUMENTS%", documents, profile.UserProfile),
            ("%SAVEDGAMES%", savedGames, profile.UserProfile),
            ("{installPath}", game.InstallPath, game.InstallPath),
            ("{steamPath}", steamPath, steamPath),
        ];
        string? anchor = null;
        foreach ((string token, string? value, string? root) in anchors)
        {
            if (t.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(root))
                {
                    return [];
                }

                anchor = root;
                t = value + t[token.Length..];
                break;
            }
        }

        t = t.Replace('\\', System.IO.Path.DirectorySeparatorChar);
        if (!System.IO.Path.IsPathRooted(t) || t.Contains('%', StringComparison.Ordinal) || t.Contains('{', StringComparison.Ordinal))
        {
            return [];
        }

        string key = KeyOf(template);
        try
        {
            string root = anchor is null
                ? System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(t)) ?? t
                : System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(anchor.Replace('\\', System.IO.Path.DirectorySeparatorChar)));
            string[] segments = t.Split(System.IO.Path.DirectorySeparatorChar);
            int star = Array.IndexOf(segments, "*");
            if (star < 0)
            {
                return Resolved(t, root, key) is { } single ? [single] : [];
            }

            if (Array.IndexOf(segments, "*", star + 1) >= 0 || segments.Any(s => s != "*" && s.Contains('*', StringComparison.Ordinal)))
            {
                return [];
            }

            string parent = string.Join(System.IO.Path.DirectorySeparatorChar, segments[..star]);
            string rest = string.Join(System.IO.Path.DirectorySeparatorChar, segments[(star + 1)..]);
            parent = parent.Length == 0 ? System.IO.Path.DirectorySeparatorChar.ToString() : parent;
            if (!Directory.Exists(parent) || !IsSafe(parent, root))
            {
                return [];
            }

            var list = new List<SettingsTarget>();
            foreach (string match in Directory.EnumerateDirectories(parent, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }).Order(StringComparer.Ordinal))
            {
                string name = System.IO.Path.GetFileName(match);
                if (Resolved(System.IO.Path.Combine(match, rest), root, $"{key}.{KeyOf(name)}") is { } target)
                {
                    list.Add(target);
                }
            }

            return list;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Expands one template; <see langword="null"/> when it cannot be resolved to one absolute path (none or several).</summary>
    public static SettingsTarget? Expand(string template, Game game, IKioskProfilePaths profile, string? steamPath = null) =>
        ExpandAll(template, game, profile, steamPath) is [var only] ? only : null;

    private static SettingsTarget? Resolved(string path, string root, string key)
    {
        string full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));

        // ".." must not climb out of the folder the template is anchored to, and the result is checked again for a
        // launcher's sign-in (a "*" or ".." may have led there).
        return IsUnder(full, root) && !GameSettingsPaths.HoldsCredentials(full) && !full.Equals(System.IO.Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
            ? new SettingsTarget(key, full, root)
            : null;
    }

    /// <summary>
    /// Every resolved place of <paramref name="game"/>'s settings paths, one key each (unresolvable ones left out,
    /// duplicates collapsed): what the club's baseline snapshot keeps and what is cleared before it is put back.
    /// </summary>
    public static IReadOnlyList<SettingsTarget> Targets(Game game, IKioskProfilePaths profile, string? steamPath = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        var list = new List<SettingsTarget>();
        foreach (string template in game.SettingsPaths ?? Array.Empty<string>())
        {
            foreach (SettingsTarget target in ExpandAll(template, game, profile, steamPath))
            {
                if (list.TrueForAll(x => x.Key != target.Key && !x.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(target);
                }
            }
        }

        return list;
    }

    /// <summary>
    /// The player's side of the settings, keyed by template so a bundle made on one PC lands on any other: for a
    /// <c>*</c> template, the match written last (the Steam account that played) when packing, every match when
    /// <paramref name="forRestore"/> (whichever account the next launch uses finds the settings).
    /// </summary>
    public static IReadOnlyList<SettingsTarget> PlayerTargets(Game game, IKioskProfilePaths profile, string? steamPath = null, bool forRestore = false)
    {
        ArgumentNullException.ThrowIfNull(game);
        var list = new List<SettingsTarget>();
        foreach (string template in game.SettingsPaths ?? Array.Empty<string>())
        {
            string key = KeyOf(template);
            if (list.Exists(x => x.Key == key))
            {
                continue;
            }

            IReadOnlyList<SettingsTarget> found = ExpandAll(template, game, profile, steamPath);
            bool wildcard = found.Count > 0 && found[0].Key != key;
            if (!wildcard)
            {
                list.AddRange(found);
            }
            else if (forRestore)
            {
                list.AddRange(found.Select(t => t with { Key = key }));
            }
            else if (found.Where(t => File.Exists(t.Path) || Directory.Exists(t.Path)).OrderByDescending(t => LastWrite(t.Path)).FirstOrDefault() is { Path: not null } newest)
            {
                list.Add(newest with { Key = key });
            }
        }

        return list;
    }

    /// <summary>The newest write under <paramref name="path"/> (the file, or any file in the directory).</summary>
    private static DateTime LastWrite(string path)
    {
        if (File.Exists(path))
        {
            return File.GetLastWriteTimeUtc(path);
        }

        // The files tell who played last; an empty folder only by its own time.
        DateTime? newest = null;
        foreach (string file in Directory.EnumerateFiles(path, "*", SafeEnumeration))
        {
            DateTime at = File.GetLastWriteTimeUtc(file);
            newest = newest is { } n && n >= at ? n : at;
        }

        return newest ?? Directory.GetLastWriteTimeUtc(path);
    }

    /// <summary>
    /// Writes the existing targets into a zip at <paramref name="zipPath"/>. Returns the number of files packed, or -1 when
    /// they add up to more than <paramref name="maxBytes"/> (nothing is written then: a misconfigured path such as a whole
    /// profile folder is refused before it is compressed). With 0 files no zip is written unless
    /// <paramref name="writeEmpty"/> (a baseline snapshot must record "nothing was there").
    /// </summary>
    public static int Pack(IKioskFileAccess access, IReadOnlyList<SettingsTarget> targets, string zipPath, long maxBytes, bool writeEmpty = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(targets);
        if (access.Run(() => FilesOf(targets, maxBytes, cancellationToken)) is not { } files)
        {
            return -1;
        }

        if (files.Count == 0 && !writeEmpty)
        {
            return 0;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach ((string entry, string source) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Shared read: a running game keeps its config open for writing, and the save during play must still read it.
            using FileStream input = access.Run(() => new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            ZipArchiveEntry created = zip.CreateEntry(entry, CompressionLevel.Optimal);
            DateTime written = File.GetLastWriteTime(input.SafeFileHandle);
            if (written.Year is >= 1980 and <= 2107)
            {
                created.LastWriteTime = written;
            }

            using Stream output = created.Open();
            input.CopyTo(output);
        }

        return files.Count;
    }

    /// <summary>The files at the targets with their entry names; <see langword="null"/> when they add up to more than <paramref name="maxBytes"/>.</summary>
    private static List<(string Entry, string Source)>? FilesOf(IReadOnlyList<SettingsTarget> targets, long maxBytes, CancellationToken cancellationToken)
    {
        var files = new List<(string Entry, string Source)>();
        long total = 0;
        foreach (SettingsTarget target in targets)
        {
            if (!IsSafe(target.Path, target.Anchor))
            {
                continue;
            }

            if (File.Exists(target.Path))
            {
                if (GameSettingsPaths.HoldsCredentials(target.Path))
                {
                    continue;
                }

                total += new FileInfo(target.Path).Length;
                files.Add(($"{target.Key}/f/{Path.GetFileName(target.Path)}", target.Path));
            }
            else if (Directory.Exists(target.Path))
            {
                foreach (string file in Directory.EnumerateFiles(target.Path, "*", SafeEnumeration))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (GameSettingsPaths.HoldsCredentials(file))
                    {
                        // A launcher's sign-in never travels to the next player's PC (D-114).
                        continue;
                    }

                    total += new FileInfo(file).Length;
                    if (total > maxBytes)
                    {
                        return null;
                    }

                    string relative = Path.GetRelativePath(target.Path, file).Replace(Path.DirectorySeparatorChar, '/');
                    files.Add(($"{target.Key}/d/{relative}", file));
                }
            }

            if (total > maxBytes)
            {
                return null;
            }
        }

        return files;
    }

    /// <summary>
    /// Restores a zip written by <see cref="Pack"/>. File entries land only on a file target of the same name, directory
    /// entries under their directory target; several targets may share a key (every Steam account of a <c>*</c> template,
    /// <see cref="PlayerTargets"/>) and each gets the entry. Entries of an unknown key, of the wrong kind, escaping their
    /// target, crossing a reparse point or reaching a launcher's sign-in are skipped. Returns the number of files written.
    /// </summary>
    public static int Unpack(IKioskFileAccess access, string zipPath, IReadOnlyList<SettingsTarget> targets, ICollection<string>? refused = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(targets);
        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        return access.Run(() => Unpack(zip, targets, refused));
    }

    private static int Unpack(ZipArchive zip, IReadOnlyList<SettingsTarget> targets, ICollection<string>? refused)
    {
        ILookup<string, SettingsTarget> byKey = targets.ToLookup(t => t.Key);
        int written = 0;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                continue;
            }

            string[] parts = entry.FullName.Split('/', 3);
            if (parts.Length != 3 || !byKey.Contains(parts[0]))
            {
                continue;
            }

            foreach (SettingsTarget target in byKey[parts[0]])
            {
                if (Destination(target, parts[1], parts[2]) is not { } destination
                    || !IsSafe(destination, target.Anchor) || GameSettingsPaths.HoldsCredentials(destination))
                {
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                    written++;
                }
                catch (UnauthorizedAccessException)
                {
                    refused?.Add(destination);
                }
            }
        }

        return written;
    }

    /// <summary>Where entry <paramref name="kind"/>/<paramref name="name"/> goes under <paramref name="target"/>, or null when it does not belong there.</summary>
    private static string? Destination(SettingsTarget target, string kind, string name)
    {
        if (kind == "f")
        {
            return string.Equals(name, Path.GetFileName(target.Path), StringComparison.OrdinalIgnoreCase) ? target.Path : null;
        }

        if (kind != "d")
        {
            return null;
        }

        string destination = Path.GetFullPath(Path.Combine(target.Path, name.Replace('/', Path.DirectorySeparatorChar)));
        return IsUnder(destination, target.Path) && destination.Length != target.Path.Length ? destination : null;
    }

    /// <summary>
    /// Removes what is at the targets (a file target's file, a directory target's folder), so a baseline snapshot can be put
    /// back without the previous player's extra files. Targets behind a reparse point are left alone; a reparse point
    /// inside a directory target is removed as a link, never followed. What the kiosk user has no right to change is left
    /// and added to <paramref name="refused"/>.
    /// </summary>
    public static void Clear(IKioskFileAccess access, IReadOnlyList<SettingsTarget> targets, ICollection<string>? refused = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(targets);
        access.Run(() => Clear(targets, refused));
    }

    private static void Clear(IReadOnlyList<SettingsTarget> targets, ICollection<string>? refused)
    {
        foreach (SettingsTarget target in targets)
        {
            if (!IsSafe(target.Path, target.Anchor))
            {
                continue;
            }

            try
            {
                if (File.Exists(target.Path))
                {
                    File.Delete(target.Path);
                }
                else if (Directory.Exists(target.Path))
                {
                    Directory.Delete(target.Path, recursive: true);
                }
            }
            catch (UnauthorizedAccessException)
            {
                refused?.Add(target.Path);
            }
        }
    }

    /// <summary><see langword="true"/> when nothing from <paramref name="anchor"/> (exclusive) down to <paramref name="path"/> (inclusive) is a reparse point.</summary>
    public static bool IsSafe(string path, string anchor)
    {
        string current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchor));
        if (!IsUnder(current, root))
        {
            return false;
        }

        while (current.Length > root.Length)
        {
            var info = new FileInfo(current);
            if (info.Exists || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }

            string? parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                break;
            }

            current = parent;
        }

        return true;
    }

    private static bool IsUnder(string path, string root)
    {
        string p = Path.TrimEndingDirectorySeparator(path);
        string r = Path.TrimEndingDirectorySeparator(root);
        // A drive / file-system root keeps its separator after trimming ("C:\", "/").
        string prefix = Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar;
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
