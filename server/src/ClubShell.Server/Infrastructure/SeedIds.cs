using Dapper;
using Npgsql;

namespace ClubShell.Server.Infrastructure;

/// <summary>
/// The row ids of a seed file in one club (D-136). <c>games.id</c> and <c>products.id</c> are unique across the server, so
/// the file's id belongs to one club only — the first to take it, which keeps it for good — and every other club gets an
/// id made of the club and the file's id, the same at every start.
/// </summary>
public static class SeedIds
{
    /// <summary>File id → id of the row in <paramref name="clubId"/>. <paramref name="table"/> is <c>games</c> or <c>products</c>.</summary>
    public static async Task<Dictionary<Guid, Guid>> ResolveAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, Guid clubId, IEnumerable<Guid> fileIds)
    {
        var own = fileIds.Distinct().ToDictionary(id => id, id => DevSeed.Sid($"{table}:{clubId}:{id}"));
        var clubs = (await c.QueryAsync<(Guid Id, Guid ClubId)>(
            $"SELECT id, club_id FROM {table} WHERE id = ANY(@ids)", new { ids = own.Keys.Concat(own.Values).ToArray() }, tx))
            .ToDictionary(r => r.Id, r => r.ClubId);
        return own.ToDictionary(
            p => p.Key,
            p => clubs.TryGetValue(p.Key, out var owner) ? (owner == clubId ? p.Key : p.Value) : (clubs.ContainsKey(p.Value) ? p.Value : p.Key));
    }
}
