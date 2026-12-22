/**
 * Game catalogue of the player shell: the club's games (add, edit, delete — saved at once), and their order, featured
 * and hidden marks — a draft of `catalog` in the club settings, saved with the save bar.
 */
import { useEffect, useMemo, useRef, useState } from 'react';
import clsx from 'clsx';
import {
  AdminError,
  clubApi,
  mediaUrl,
  TRAILER_MAX_BYTES,
  uploadGameTrailer,
  type AdminGame,
  type AdminTrailer,
  type ClubSettings,
  type GameInput,
  type GameRegistryValue,
  type SettingsPreset,
} from '@/api';
import { describe } from '@/errors';
import { dateLocale, t } from '@/i18n';
import { CheckIcon, ChevronDownIcon, GamepadIcon, SearchIcon } from '@/icons';
import { useClubSettings } from '@/settings';
import { Button, Chip, Field, Input, inputCls, Note, PageHeader, SaveBar, Section, Table, Toggle } from '@/ui';
import { FieldGroup, OwnerPage } from './ownerKit';

const LAUNCHER: Record<string, string> = {
  steam: 'Steam',
  epic: 'Epic Games',
  riot: 'Riot',
  battlenet: 'Battle.net',
  battleNet: 'Battle.net',
  exe: 'Отдельно',
  ea: 'EA',
  ubisoft: 'Ubisoft',
  standalone: 'Отдельно',
};

/** An exit code as the agent's log writes it: small ones as is, an NTSTATUS in hex (`0xC0000135`); null for none or 0. */
function exitCodeText(code: number | null | undefined): string | null {
  if (code == null || code === 0 || code === -1) return null;
  if (code > 0 && code < 0x10000) return String(code);
  return `0x${(code >>> 0).toString(16).toUpperCase().padStart(8, '0')}`;
}

/** Launchers the owner can pick for a game, in the order of the form. */
const LAUNCHERS: { key: string; label: string }[] = [
  { key: 'exe', label: 'Программа (.exe)' },
  { key: 'steam', label: 'Steam' },
  { key: 'epic', label: 'Epic Games' },
  { key: 'riot', label: 'Riot' },
  { key: 'battleNet', label: 'Battle.net' },
  { key: 'ea', label: 'EA' },
  { key: 'ubisoft', label: 'Ubisoft' },
];

/** Category keys the player shell names (its `games.cat.*`), with the console's labels. */
const CATEGORIES: { key: string; label: string }[] = [
  { key: 'shooter', label: 'Шутер' },
  { key: 'moba', label: 'MOBA' },
  { key: 'battleRoyale', label: 'Королевская битва' },
  { key: 'action', label: 'Экшен' },
  { key: 'strategy', label: 'Стратегия' },
  { key: 'racing', label: 'Гонки' },
  { key: 'sports', label: 'Спорт' },
  { key: 'rpg', label: 'RPG' },
  { key: 'sandbox', label: 'Песочница' },
  { key: 'survival', label: 'Выживание' },
  { key: 'simulation', label: 'Симулятор' },
  { key: 'fighting', label: 'Файтинг' },
  { key: 'horror', label: 'Хоррор' },
  { key: 'casual', label: 'Казуальные' },
  { key: 'coop', label: 'Кооператив' },
  { key: 'multiplayer', label: 'Мультиплеер' },
  { key: 'singleplayer', label: 'Одиночная' },
  { key: 'competitive', label: 'Соревновательные' },
  { key: 'arcade', label: 'Аркады' },
  { key: 'hero', label: 'Геройские' },
  { key: 'openWorld', label: 'Открытый мир' },
];

const MAX_CATEGORIES = 5;

/** A full Windows path to an .exe: a drive (`G:\`) or a share (`\\nas\games\`), as the server checks it. */
const EXE_PATH = /^(?:[A-Za-z]:\\|\\\\[^\\/:*?"<>|]+\\[^\\/:*?"<>|]+\\)[^/:*?"<>|]*\.exe$/i;

interface GameForm {
  title: string;
  launcher: string;
  exePath: string;
  args: string;
  launcherAppId: string;
  coverUrl: string;
  category: string[];
  description: string;
  videoUrl: string;
  /** Registry values, one per line: `HKCU\Software\…\Name = dword:1` or `… = "text"`. */
  registry: string;
  /** «Запускать без прав администратора»: an exe whose manifest asks for them starts as the player (SHELL_CHANGES 96). */
  runAsInvoker: boolean;
  /** «Запускать с правами администратора»: an exe that truly needs them (ICCup) starts elevated in the player's session. */
  runAsAdmin: boolean;
  /** The game's own processes a launcher hands over to (ICCup → war3.exe), comma- or line-separated. */
  gameProcessNames: string;
}

const EMPTY_FORM: GameForm = {
  title: '',
  launcher: 'exe',
  exePath: '',
  args: '',
  launcherAppId: '',
  coverUrl: '',
  category: [],
  description: '',
  videoUrl: '',
  registry: '',
  runAsInvoker: false,
  runAsAdmin: false,
  gameProcessNames: '',
};

const MAX_PROCESS_NAMES = 10;

/** D-126: codes of `AdminGame.advice` (server GameAdvice.cs), worked out from the form as the owner edits it. */
export type IccupAdvice = 'iccupBypassed' | 'iccupNotElevated' | 'iccupNoGameProcess';

/** Bare image name of a path: `G:\\Warcraft III\\war3.exe` → `war3`. */
function bareImage(path: string): string {
  const file =
    path
      .trim()
      .replace(/^"+|"+$/g, '')
      .split(/[\\/]/)
      .pop() ?? '';
  return file.replace(/\.exe$/i, '').trim();
}

const WARCRAFT3_IMAGES = ['war3', 'frozen throne', 'warcraft iii', 'w3l'];

/**
 * D-126: what is known to make Warcraft III 1.26a / DotA fail online («Не удалось установить соединение с Battle.net»):
 * the card starts war3.exe itself, not the iCCup Launcher; the launcher without administrator rights; war3.exe not
 * among the game's processes. Mirrors the server's GameAdvice.For.
 */
export function iccupAdvice(
  f: Pick<GameForm, 'title' | 'launcher' | 'exePath' | 'runAsAdmin' | 'gameProcessNames'>,
): IccupAdvice[] {
  const exe = bareImage(f.exePath);
  if (f.launcher !== 'exe' || !exe) return [];
  if (exe.toLowerCase().includes('iccup')) {
    const advice: IccupAdvice[] = [];
    if (!f.runAsAdmin) advice.push('iccupNotElevated');
    if (!processNamesOf(f.gameProcessNames).some((n) => bareImage(n).toLowerCase() === 'war3'))
      advice.push('iccupNoGameProcess');
    return advice;
  }
  const title = f.title.toLowerCase();
  return WARCRAFT3_IMAGES.includes(exe.toLowerCase()) && (title.includes('iccup') || title.includes('dota'))
    ? ['iccupBypassed']
    : [];
}

function iccupAdviceText(code: IccupAdvice): string {
  switch (code) {
    case 'iccupBypassed':
      return t(
        'Путь ведёт к самому Warcraft III, а не к iCCup Launcher.exe: игра пойдёт на старые серверы Battle.net и покажет «Не удалось установить соединение с Battle.net». Укажите путь к iCCup Launcher.exe в папке игры.',
      );
    case 'iccupNotElevated':
      return t(
        'iCCup Launcher просит права администратора: без «Запускать с правами администратора» он не запускается или не настраивает war3.exe, и в игре «Не удалось установить соединение с Battle.net».',
      );
    case 'iccupNoGameProcess':
      return t('Впишите war3.exe в «Процессы игры»: лаунчер передаёт игру ему и может закрыться.');
  }
}

/** The process names as typed: separated by commas or lines, `.exe` added where left out. */
function processNamesOf(text: string): string[] {
  const names: string[] = [];
  for (const raw of text.split(/[,\n]/)) {
    const name = raw.trim().replace(/^"+|"+$/g, '');
    if (!name) continue;
    const full = /\.exe$/i.test(name) ? name : `${name}.exe`;
    if (!names.some((n) => n.toLowerCase() === full.toLowerCase())) names.push(full);
  }
  return names;
}

const MAX_REGISTRY_VALUES = 20;
const DWORD_MAX = 4294967295;

/** One line of the registry editor: the value's full path, then `= dword:N` (decimal, or 0x… hex) or `= "text"`. */
function registryLineOf(v: GameRegistryValue): string {
  const value = v.type === 'dword' ? `dword:${v.value}` : JSON.stringify(String(v.value));
  return `${v.key}\\${v.name} = ${value}`;
}

/** The registry editor's lines as values, or the first wrong line's number. */
function parseRegistry(text: string): { values: GameRegistryValue[] } | { line: number } {
  const values: GameRegistryValue[] = [];
  const lines = text.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i]!.trim();
    if (!line) continue;
    const m = /^(.+?)\s*=\s*(.+)$/.exec(line);
    const path = m?.[1]?.trim().replace(/\//g, '\\').replace(/\\+$/, '') ?? '';
    const cut = path.lastIndexOf('\\');
    const key = path.slice(0, cut);
    const name = path.slice(cut + 1).trim();
    const raw = m?.[2]?.trim() ?? '';
    if (cut <= 0 || !name || !/^(?:(?:HKCU|HKEY_CURRENT_USER)\\)?Software\\./i.test(key)) return { line: i + 1 };
    const dword = /^dword:\s*(0x[0-9a-f]{1,8}|\d{1,10})$/i.exec(raw);
    if (dword) {
      const n = Number(dword[1]);
      if (!Number.isInteger(n) || n < 0 || n > DWORD_MAX) return { line: i + 1 };
      values.push({ key, name, type: 'dword', value: n });
      continue;
    }
    if (!raw.startsWith('"')) return { line: i + 1 };
    try {
      const s: unknown = JSON.parse(raw);
      if (typeof s !== 'string' || s.length > 1024) return { line: i + 1 };
      values.push({ key, name, type: 'string', value: s });
    } catch {
      return { line: i + 1 };
    }
  }
  return values.length > MAX_REGISTRY_VALUES ? { line: MAX_REGISTRY_VALUES + 1 } : { values };
}

/** A trailer link the server takes (https only); whether it is a playable file shows in the preview. */
const VIDEO_URL = /^https:\/\/\S+$/i;

function formOf(g: AdminGame): GameForm {
  const steamCover = g.launcher === 'steam' && g.coverUrl === steamCoverUrl(g.launcherAppId ?? '');
  return {
    title: g.title,
    launcher: g.launcher === 'battlenet' ? 'battleNet' : g.launcher,
    exePath: g.exePath ?? '',
    args: g.args ?? '',
    launcherAppId: g.launcherAppId ?? '',
    // The store art of a Steam game follows its id by itself.
    coverUrl: steamCover ? '' : (g.coverUrl ?? ''),
    category: g.category,
    description: g.description ?? '',
    videoUrl: g.videoUrl ?? '',
    registry: (g.registryValues ?? []).map(registryLineOf).join('\n'),
    runAsInvoker: g.runAsInvoker ?? false,
    runAsAdmin: g.runAsAdmin ?? false,
    gameProcessNames: (g.gameProcessNames ?? []).join(', '),
  };
}

function steamCoverUrl(appId: string): string {
  return `https://cdn.cloudflare.steamstatic.com/steam/apps/${appId}/library_600x900.jpg`;
}

/** Explorer's "Copy as path" wraps the path in quotes. */
const unquote = (s: string): string => s.trim().replace(/^"+|"+$/g, '');

/** A Steam store link turns into its app id (`store.steampowered.com/app/730/…` → `730`). */
const steamId = (s: string): string => /store\.steampowered\.com\/app\/(\d+)/i.exec(s)?.[1] ?? s.trim();

/** The form's problem in the console's words, or null when it can be saved. */
function problem(f: GameForm): string | null {
  if (!f.title.trim()) return t('Введите название');
  if (f.launcher === 'exe') {
    if (!EXE_PATH.test(unquote(f.exePath)))
      return t('Укажите полный путь к .exe, например G:\\Games\\CS 1.6\\cstrike.exe');
  } else if (f.launcher === 'steam') {
    if (!/^\d{1,10}$/.test(f.launcherAppId.trim())) return t('Укажите номер игры в Steam');
  } else if (!f.launcherAppId.trim()) {
    return t('Укажите код игры в лаунчере');
  }
  const cover = f.coverUrl.trim();
  if (cover && !/^https?:\/\/\S+$/i.test(cover)) return t('Обложка — ссылка на картинку (https://…)');
  const video = f.videoUrl.trim();
  if (video && !VIDEO_URL.test(video)) return t('Ролик — ссылка https://… на файл .mp4 или .webm');
  const registry = parseRegistry(f.registry);
  if ('line' in registry)
    return registry.line > MAX_REGISTRY_VALUES
      ? t('Значений реестра — не больше {n}', { n: MAX_REGISTRY_VALUES })
      : t('Реестр, строка {n}: нужен вид HKCU\\Software\\…\\Имя = dword:1 или = "текст"', { n: registry.line });
  if (f.launcher === 'exe') {
    const names = processNamesOf(f.gameProcessNames);
    if (names.length > MAX_PROCESS_NAMES) return t('Процессов игры — не больше {n}', { n: MAX_PROCESS_NAMES });
    if (names.some((n) => n.length > 64 || /[\\/:*?"<>|]/.test(n)))
      return t('Процессы игры — только имена файлов, например war3.exe');
  }
  return null;
}

function inputOf(f: GameForm): GameInput {
  const exe = f.launcher === 'exe';
  return {
    title: f.title.trim(),
    launcher: f.launcher,
    exePath: exe ? unquote(f.exePath) : null,
    launcherAppId: exe ? null : f.launcherAppId.trim(),
    args: f.args.trim() || null,
    coverUrl: f.coverUrl.trim() || null,
    category: f.category,
    description: f.description.trim() || null,
    videoUrl: f.videoUrl.trim() || null,
    registryValues: (() => {
      const r = parseRegistry(f.registry);
      return 'values' in r ? r.values : [];
    })(),
    // Only an exe game starts its own process; a launcher game's flags are left off.
    runAsInvoker: exe && f.runAsInvoker && !f.runAsAdmin,
    runAsAdmin: exe && f.runAsAdmin,
    gameProcessNames: exe ? processNamesOf(f.gameProcessNames) : [],
  };
}

function Arrow({ up }: { up: boolean }): JSX.Element {
  return <ChevronDownIcon size={16} className={clsx(up && 'rotate-180')} />;
}

/**
 * A game's cover as the catalogue shows it: the picture plain (no art scrims, unlike `GameArt`, which is made for text
 * on top), on the art surface; with no link, or a link that does not load, the blueprint grid and a gamepad.
 */
function Cover({ src, className }: { src: string | null | undefined; className?: string }): JSX.Element {
  const [failed, setFailed] = useState<string | null>(null);
  const shown = src && failed !== src ? src : null;
  return (
    <span
      aria-hidden="true"
      className={clsx('relative block shrink-0 overflow-hidden border border-line bg-art', className)}
    >
      {shown ? (
        <img
          key={shown}
          src={shown}
          alt=""
          loading="lazy"
          decoding="async"
          referrerPolicy="no-referrer"
          onError={() => setFailed(shown)}
          className="h-full w-full object-cover"
        />
      ) : (
        <span className="absolute inset-0 flex items-center justify-center text-muted/70">
          <span className="hud-grid absolute inset-0" />
          <GamepadIcon size={16} className="relative" />
        </span>
      )}
    </span>
  );
}

/** «24 МБ», «460 КБ». */
function fileSize(bytes: number): string {
  return bytes >= 1024 * 1024
    ? t('{n} МБ', { n: Math.max(1, Math.round(bytes / 1024 / 1024)) })
    : t('{n} КБ', { n: Math.max(1, Math.round(bytes / 1024)) });
}

/** What the club server says of its copy of the trailer (D-97), in the console's words, with the line's tone. */
function trailerStatus(
  tr: AdminTrailer,
  size?: { width: number; height: number } | null,
): { text: string; tone: 'ok' | 'warn' | 'muted' } {
  if (tr.status === 'searching') return { text: t('Ищем трейлер в Steam…'), tone: 'muted' };
  if (tr.status === 'downloading')
    return {
      text:
        tr.reason === 'unreachable' ? t('Скачивается… ссылка пока не отвечает, сервер повторит') : t('Скачивается…'),
      tone: 'muted',
    };
  if (tr.status === 'ready') {
    const from =
      tr.origin === 'upload' ? t('загружен') : tr.origin === 'found' ? t('найден в Steam') : t('скачан по ссылке');
    const parts = [t('Готово'), ...(size ? [`${size.width}×${size.height}`] : []), fileSize(tr.size ?? 0), from];
    return { text: parts.join(' · '), tone: 'ok' };
  }
  const reasons: Record<string, string> = {
    notAVideo: t(
      'Не удалось: это не видеофайл (например, YouTube). Нужна прямая ссылка на .mp4 или .webm — или загрузите видео.',
    ),
    streamingFormat: t('Не удалось: это потоковое видео (HLS/DASH). Нужна ссылка на один файл .mp4 или .webm.'),
    tooLarge: t('Не удалось: файл больше {n} МБ', { n: TRAILER_MAX_BYTES / 1024 / 1024 }),
    unavailable: t('Не удалось: по ссылке ничего нет'),
    unreachable: t('Не удалось: сервер клуба не достучался до ссылки'),
    notFound: t('В Steam трейлер не найден — добавьте ссылку или загрузите видео'),
    fileLost: t('Файл ролика пропал с сервера — загрузите его заново'),
  };
  return { text: reasons[tr.reason ?? ''] ?? t('Не удалось скачать ролик'), tone: 'warn' };
}

/** Why the card's link gave no trailer, in a few words (D-97). */
function linkProblem(tr: AdminTrailer): string {
  if (/(^|\.)(youtube\.com|youtu\.be)$/i.test(hostOf(tr.failedLink))) return 'YouTube';
  const why: Record<string, string> = {
    notAVideo: t('не видеофайл'),
    streamingFormat: t('потоковое видео'),
    tooLarge: t('больше {n} МБ', { n: TRAILER_MAX_BYTES / 1024 / 1024 }),
    unreachable: t('не отвечает'),
    unavailable: t('файла нет'),
  };
  return why[tr.failedReason ?? ''] ?? t('не скачалась');
}

function hostOf(url: string | null | undefined): string {
  try {
    return url ? new URL(url).hostname : '';
  } catch {
    return '';
  }
}

/** The status, said after the failed link it stands in for: «Ссылка не подошла (YouTube) — найден в Steam · 1920×1080». */
function replacedStatus(
  tr: AdminTrailer,
  size?: { width: number; height: number } | null,
): { text: string; tone: 'ok' | 'warn' | 'muted' } {
  const prefix = t('Ссылка не подошла ({why})', { why: linkProblem(tr) });
  if (tr.status === 'ready') {
    const parts = [t('найден в Steam'), ...(size ? [`${size.width}×${size.height}`] : []), fileSize(tr.size ?? 0)];
    return { text: `${prefix} — ${parts.join(' · ')}`, tone: 'ok' };
  }
  const plain = trailerStatus({ ...tr, failedReason: null });
  return { text: `${prefix} — ${plain.text}`, tone: tr.status === 'failed' ? 'warn' : 'muted' };
}

/** The upload's refusal in the console's words. */
function uploadProblem(e: unknown): string {
  if (e instanceof AdminError && e.details?.['field'] === 'file') {
    if (e.details['reason'] === 'format') return t('Это не видеофайл: нужен MP4 (H.264) или WebM');
    if (e.details['reason'] === 'max') return t('Файл больше {n} МБ', { n: TRAILER_MAX_BYTES / 1024 / 1024 });
  }
  return describe(e);
}

/**
 * The trailer of a game (D-97): the link (as before), «Загрузить видео» with progress, how far the club server got
 * with its own copy, and the preview — the stored copy once it is there, else the typed link.
 */
function TrailerField({
  game,
  link,
  onLink,
  onChanged,
}: {
  game: AdminGame | null;
  link: string;
  onLink: (url: string) => void;
  /** The server's game changed (an upload, a removal): reload the list. */
  onChanged: () => void;
}): JSX.Element {
  const input = useRef<HTMLInputElement>(null);
  const [progress, setProgress] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [uploaded, setUploaded] = useState<AdminTrailer | null>(null);
  const [removing, setRemoving] = useState(false);
  /** The stored copy's frame size, read by the preview (D-97: the owner wants trailers that look good). */
  const [frame, setFrame] = useState<{ url: string; width: number; height: number } | null>(null);
  const saved = (game?.videoUrl ?? '') === link.trim();
  // A fresh upload shows at once; the list catches up.
  const trailer = uploaded ?? (saved ? (game?.trailer ?? null) : null);
  const stored = trailer?.status === 'ready' ? mediaUrl(trailer.url) : null;
  const size = frame && frame.url === stored ? frame : null;
  const status = trailer ? (trailer.failedReason ? replacedStatus(trailer, size) : trailerStatus(trailer, size)) : null;
  // The club's target is 1080p: below it a trailer looks soft on the PCs' screens.
  const lowRes = size !== null && Math.min(size.width, size.height) < 1080;
  const typed = VIDEO_URL.test(link.trim()) ? link.trim() : null;

  const pick = async (file: File | undefined): Promise<void> => {
    if (!file || !game) return;
    if (file.size > TRAILER_MAX_BYTES) {
      setError(t('Файл больше {n} МБ', { n: TRAILER_MAX_BYTES / 1024 / 1024 }));
      return;
    }
    setError(null);
    setProgress(0);
    try {
      const r = await uploadGameTrailer(game.id, file, setProgress);
      setUploaded(r.trailer);
      // The upload replaces the card's link.
      onLink('');
      onChanged();
    } catch (e) {
      setError(uploadProblem(e));
    } finally {
      setProgress(null);
      if (input.current) input.current.value = '';
    }
  };

  const remove = async (): Promise<void> => {
    if (!game) return;
    setRemoving(true);
    setError(null);
    try {
      await clubApi.removeGameTrailer(game.id);
      setUploaded(null);
      onLink('');
      onChanged();
    } catch (e) {
      setError(describe(e));
    } finally {
      setRemoving(false);
    }
  };

  return (
    <div className="flex flex-col gap-2" data-testid="trailer">
      <Field
        label={t('Ролик')}
        hint={t(
          'Прямая ссылка на файл .mp4/.webm или видео с компьютера: MP4 (H.264), 1920×1080, до 500 МБ. Сервер клуба хранит копию, и ПК играют её без интернета. Пусто — сервер сам поищет трейлер в Steam.',
        )}
      >
        <Input
          inputMode="url"
          autoComplete="off"
          spellCheck={false}
          placeholder="https://…/trailer.mp4"
          value={link}
          onChange={(e) => {
            setUploaded(null);
            onLink(e.target.value);
          }}
        />
      </Field>
      <div className="flex flex-wrap items-center gap-2">
        <Button
          size="sm"
          variant="secondary"
          disabled={!game || progress !== null}
          onClick={() => input.current?.click()}
        >
          {progress !== null ? t('Загрузка… {n}%', { n: Math.round(progress * 100) }) : t('Загрузить видео')}
        </Button>
        {game && (trailer || game.videoUrl) && progress === null && (
          <Button size="sm" variant="ghost" disabled={removing} onClick={() => void remove()}>
            {t('Убрать ролик')}
          </Button>
        )}
        {!game && <span className="text-xs text-muted">{t('Видео можно загрузить после добавления игры')}</span>}
        <input
          ref={input}
          type="file"
          accept="video/mp4,video/webm,.mp4,.webm"
          aria-label={t('Видеофайл ролика')}
          className="hidden"
          onChange={(e) => void pick(e.target.files?.[0])}
        />
      </div>
      {progress !== null && (
        <div
          role="progressbar"
          aria-label={t('Загрузка видео')}
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={Math.round(progress * 100)}
          className="h-1 w-56 overflow-hidden rounded-full bg-text/[0.08]"
        >
          <div className="h-full bg-accent transition-[width]" style={{ width: `${Math.round(progress * 100)}%` }} />
        </div>
      )}
      {status && (
        <span
          role="status"
          className={clsx(
            'text-xs',
            status.tone === 'ok'
              ? lowRes
                ? 'text-warning'
                : 'text-dim'
              : status.tone === 'warn'
                ? 'font-medium text-warning'
                : 'text-muted',
          )}
        >
          {status.text}
        </span>
      )}
      {lowRes && size && (
        <span className="text-xs font-medium text-warning">
          {t('Ниже 1080p ({w}×{h}): на ПК ролик будет мягче картинки. Лучше 1920×1080.', {
            w: size.width,
            h: size.height,
          })}
        </span>
      )}
      {error && <span className="text-xs font-medium text-warning">{error}</span>}
      {(stored ?? typed) && (
        <TrailerPreview
          url={(stored ?? typed) as string}
          onSize={(width, height) => stored && setFrame({ url: stored, width, height })}
        />
      )}
    </div>
  );
}

/** The trailer as the PCs play it (muted, looped); a link that is not a playable file says so before it is saved. */
function TrailerPreview({
  url,
  onSize,
}: {
  url: string;
  /** The video's frame size, once its metadata is in. */
  onSize?: (width: number, height: number) => void;
}): JSX.Element {
  const [src, setSrc] = useState(url);
  const [broken, setBroken] = useState(false);

  // A typed link settles first: no request per keystroke.
  useEffect(() => {
    const timer = window.setTimeout(() => {
      setSrc(url);
      setBroken(false);
    }, 500);
    return () => window.clearTimeout(timer);
  }, [url]);

  return (
    <div aria-live="polite">
      {broken ? (
        <span className="text-xs font-medium text-warning">
          {t('Ролик не открывается: нужна прямая ссылка на файл .mp4 или .webm')}
        </span>
      ) : (
        <video
          key={src}
          src={src}
          muted
          loop
          autoPlay
          playsInline
          controls
          preload="metadata"
          aria-label={t('Ролик')}
          onError={() => setBroken(true)}
          onLoadedMetadata={(e) => {
            const v = e.currentTarget;
            if (v.videoWidth > 0 && v.videoHeight > 0) onSize?.(v.videoWidth, v.videoHeight);
          }}
          className="aspect-video w-56 rounded-md border border-line bg-art object-cover"
        />
      )}
    </div>
  );
}

/** Add or edit one game of the club; saves straight to the server. */
function GameEditor({
  game,
  clubZones,
  onDone,
  onCancel,
  onChanged,
}: {
  game: AdminGame | null;
  /** The club's zones (club settings); a zone the game names that is no longer among them still shows. */
  clubZones: string[];
  onDone: () => void;
  onCancel: () => void;
  /** Saved on the server without closing the editor (the trailer): reload the list. */
  onChanged: () => void;
}): JSX.Element {
  const [form, setForm] = useState<GameForm>(() => (game ? formOf(game) : EMPTY_FORM));
  const savedZones = game?.zones ?? [];
  const [zones, setZones] = useState<string[]>(savedZones);
  const zoneChips = [...clubZones, ...zones.filter((z) => !clubZones.includes(z))];
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const set = (p: Partial<GameForm>): void => setForm((f) => ({ ...f, ...p }));
  // Only a card that is sent has to pass the checks: zones alone go without it (SHELL_CHANGES 61).
  const cardChanged = !game || JSON.stringify(inputOf(form)) !== JSON.stringify(inputOf(formOf(game)));
  const issue = cardChanged ? problem(form) : null;
  const exe = form.launcher === 'exe';
  const steam = form.launcher === 'steam';
  const cover =
    form.coverUrl.trim() ||
    (steam && /^\d+$/.test(form.launcherAppId.trim()) ? steamCoverUrl(form.launcherAppId.trim()) : '');
  const chips = [
    ...CATEGORIES,
    ...form.category.filter((c) => !CATEGORIES.some((k) => k.key === c)).map((c) => ({ key: c, label: c })),
  ];

  const run = async (action: () => Promise<unknown>): Promise<void> => {
    setBusy(true);
    setError(null);
    try {
      await action();
      onDone();
    } catch (e) {
      setError(describe(e));
    } finally {
      setBusy(false);
      setConfirmDelete(false);
    }
  };

  // Zones are saved on their own (they do not make a starter game the club's), after the card. A card left as it was is
  // not saved at all: its PUT would make a starter game the club's and stop the seed from updating it (SHELL_CHANGES 61).
  // `added`: the new game is on the server while its zones failed; the next «Сохранить» must not add it again.
  const added = useRef<string | null>(null);
  const save = (): Promise<void> =>
    run(async () => {
      let id = game?.id ?? added.current;
      if (id === null) {
        id = added.current = (await clubApi.addGame(inputOf(form))).game.id;
        onChanged();
      } else if (cardChanged) await clubApi.saveGame(id, inputOf(form));
      if (JSON.stringify(zones) !== JSON.stringify(savedZones)) await clubApi.saveGameZones(id, zones);
    });

  return (
    <Section variant="solid" title={game ? t('Игра · {title}', { title: game.title }) : t('Новая игра')}>
      <div className="grid grid-cols-1 gap-6 md:grid-cols-[minmax(0,1fr)_8.5rem]">
        <div className="grid grid-cols-1 items-start gap-x-5 gap-y-4 lg:grid-cols-2">
          <Field label={t('Название')}>
            <Input value={form.title} maxLength={100} onChange={(e) => set({ title: e.target.value })} />
          </Field>
          <Field label={t('Как запускается')}>
            <select className={inputCls} value={form.launcher} onChange={(e) => set({ launcher: e.target.value })}>
              {LAUNCHERS.map((l) => (
                <option key={l.key} value={l.key}>
                  {t(l.label)}
                </option>
              ))}
            </select>
          </Field>
          {exe ? (
            <>
              <Field
                label={t('Путь к .exe на игровых ПК')}
                hint={t(
                  'Полный путь, одинаковый на всех ПК. В проводнике: Shift + правый клик по файлу → «Копировать как путь».',
                )}
              >
                <Input
                  className="font-mono"
                  placeholder="G:\Games\Counter Strike 1.6\cstrike.exe"
                  value={form.exePath}
                  onChange={(e) => set({ exePath: e.target.value })}
                />
              </Field>
              <Field label={t('Параметры запуска')} hint={t('Необязательно, например -console -novid')}>
                <Input className="font-mono" value={form.args} onChange={(e) => set({ args: e.target.value })} />
              </Field>
              {game?.earlyExit && (
                <Note
                  note={{
                    text:
                      t('На {pc} игра закрылась через {sec} с после запуска ({time}).', {
                        pc: game.earlyExit.pc,
                        sec: game.earlyExit.playedSec,
                        time: new Date(game.earlyExit.at).toLocaleString(dateLocale()),
                      }) +
                      (exitCodeText(game.earlyExit.exitCode)
                        ? ' ' + t('Код выхода {code}.', { code: exitCodeText(game.earlyExit.exitCode) ?? '' })
                        : '') +
                      ' ' +
                      t(
                        'Если игра показала ошибку — попросите у игрока фото и журнал агента этого ПК (C:\\ProgramData\\ClubShell\\logs\\agent-ГГГГММДД.json). Если игра на самом деле работала, а закрылся её лаунчер — впишите процессы игры ниже.',
                      ),
                    tone: 'warn',
                  }}
                />
              )}
              {iccupAdvice(form).length > 0 && (
                <div className="flex flex-col gap-2" data-testid="iccup-advice">
                  {iccupAdvice(form).map((code) => (
                    <Note key={code} note={{ text: iccupAdviceText(code), tone: 'warn' }} />
                  ))}
                  {!iccupAdvice(form).includes('iccupBypassed') && (
                    <div>
                      <Button
                        onClick={() =>
                          set({
                            runAsAdmin: true,
                            runAsInvoker: false,
                            gameProcessNames: processNamesOf(form.gameProcessNames).some(
                              (n) => bareImage(n).toLowerCase() === 'war3',
                            )
                              ? form.gameProcessNames
                              : [...processNamesOf(form.gameProcessNames), 'war3.exe'].join(', '),
                          })
                        }
                      >
                        {t('Применить рекомендованные настройки')}
                      </Button>
                    </div>
                  )}
                </div>
              )}
              {game?.elevationFailure && !form.runAsInvoker && !form.runAsAdmin && (
                <Note
                  note={{
                    text: t(
                      'На {pc} игра не запустилась ({time}): ей нужны права администратора. Включите «Запускать без прав администратора» или «Запускать с правами администратора».',
                      {
                        pc: game.elevationFailure.pc,
                        time: new Date(game.elevationFailure.at).toLocaleString(dateLocale()),
                      },
                    ),
                    tone: 'warn',
                  }}
                />
              )}
              {game?.adminRefusal && form.runAsAdmin && (
                <Note
                  note={{
                    text: t(
                      'На {pc} игра не запустилась ({time}): игроки могут подменить её .exe, а он получил бы права администратора. Закройте папку от записи на ПК и запустите игру снова: {reason}',
                      {
                        pc: game.adminRefusal.pc,
                        time: new Date(game.adminRefusal.at).toLocaleString(dateLocale()),
                        reason: game.adminRefusal.reason ?? '',
                      },
                    ),
                    tone: 'warn',
                  }}
                />
              )}
              <div className="flex flex-col gap-1">
                <Toggle
                  label={t('Запускать без прав администратора')}
                  checked={form.runAsInvoker}
                  onChange={(v) => set({ runAsInvoker: v, runAsAdmin: v ? false : form.runAsAdmin })}
                />
                <p className="text-[12px] text-muted">
                  {t(
                    'Для игр и лаунчеров, которые просят права администратора (например ICCup): без этого они не запускаются под игроком.',
                  )}
                </p>
              </div>
              <div className="flex flex-col gap-1">
                <Toggle
                  label={t('Запускать с правами администратора')}
                  checked={form.runAsAdmin}
                  onChange={(v) => set({ runAsAdmin: v, runAsInvoker: v ? false : form.runAsInvoker })}
                />
                <p className="text-[12px] text-muted">
                  {t(
                    'Если без прав администратора игра открывается, но не работает (ICCup не ставит античит, не пишет в папку игры). Только эта игра и то, что она запускает, получают права; .exe и его папка должны быть закрыты от игроков на запись, иначе ПК откажется запускать.',
                  )}
                </p>
                {form.runAsAdmin && (
                  <p className="text-[12px] text-warning">
                    {t(
                      'На ПК, где учётная запись игрока — не администратор, игра работает от имени системы (SYSTEM): её «Документы», AppData и вход в лаунчер — не игрока. Играм с лаунчером и аккаунтом (GTA V и Social Club, Steam, EA, Ubisoft, Battle.net) это не подходит.',
                    )}
                  </p>
                )}
              </div>
              <Field
                label={t('Процессы игры')}
                hint={t(
                  'Необязательно. Если .exe — лаунчер, который запускает игру и закрывается: имена файлов игры через запятую, например war3.exe',
                )}
              >
                <Input
                  className="font-mono"
                  placeholder="war3.exe"
                  value={form.gameProcessNames}
                  onChange={(e) => set({ gameProcessNames: e.target.value })}
                />
              </Field>
            </>
          ) : (
            <Field
              label={steam ? t('Номер игры в Steam') : t('Код игры в лаунчере')}
              hint={
                steam
                  ? t('Число из ссылки магазина: store.steampowered.com/app/730 → 730. Можно вставить всю ссылку.')
                  : undefined
              }
            >
              <Input
                className="font-mono"
                value={form.launcherAppId}
                onChange={(e) => set({ launcherAppId: steam ? steamId(e.target.value) : e.target.value })}
              />
            </Field>
          )}
          <Field
            label={t('Обложка')}
            hint={
              steam
                ? t('Ссылка на картинку. Пусто — обложка из Steam.')
                : t('Ссылка на картинку (вертикальная, 2:3). Необязательно.')
            }
          >
            <Input placeholder="https://…" value={form.coverUrl} onChange={(e) => set({ coverUrl: e.target.value })} />
          </Field>
          <TrailerField
            game={game}
            link={form.videoUrl}
            onLink={(videoUrl) => set({ videoUrl })}
            onChanged={onChanged}
          />
          <FieldGroup label={t('Категории')} hint={t('До {n}', { n: MAX_CATEGORIES })} className="lg:col-span-2">
            <div className="flex flex-wrap gap-1.5">
              {chips.map((c) => {
                const on = form.category.includes(c.key);
                return (
                  <Chip
                    key={c.key}
                    tone="outlined"
                    pressed={on}
                    onClick={() =>
                      set({
                        category: on
                          ? form.category.filter((x) => x !== c.key)
                          : form.category.length < MAX_CATEGORIES
                            ? [...form.category, c.key]
                            : form.category,
                      })
                    }
                  >
                    {t(c.label)}
                  </Chip>
                );
              })}
            </div>
          </FieldGroup>
          {zoneChips.length > 0 && (
            <FieldGroup label={t('Зоны')} hint={t('Ничего не выбрано — все зоны')} className="lg:col-span-2">
              <div className="flex flex-wrap gap-1.5">
                {zoneChips.map((z) => {
                  const on = zones.includes(z);
                  return (
                    <Chip
                      key={z}
                      tone="outlined"
                      pressed={on}
                      onClick={() => setZones(on ? zones.filter((x) => x !== z) : [...zones, z])}
                    >
                      {z}
                    </Chip>
                  );
                })}
              </div>
            </FieldGroup>
          )}
          <Field label={t('Описание')} hint={t('Необязательно')} className="lg:col-span-2">
            <textarea
              className={clsx(inputCls, 'h-auto min-h-20 resize-y py-2.5 leading-relaxed')}
              maxLength={1000}
              value={form.description}
              onChange={(e) => set({ description: e.target.value })}
            />
          </Field>
          <Field
            label={t('Значения реестра')}
            hint={t(
              'Необязательно. Агент записывает их игроку перед каждым запуском — например, язык или полноэкранный режим. По одному в строке: HKCU\\Software\\…\\Имя = dword:1 или = "текст".',
            )}
            className="lg:col-span-2"
          >
            <textarea
              className={clsx(inputCls, 'h-auto min-h-20 resize-y py-2.5 font-mono text-[13px] leading-relaxed')}
              spellCheck={false}
              autoComplete="off"
              placeholder={'HKCU\\Software\\Valve\\Steam\\Language = "russian"'}
              value={form.registry}
              onChange={(e) => set({ registry: e.target.value })}
            />
          </Field>
        </div>
        <div className="flex flex-col gap-2">
          <span className="label-sm">{t('Обложка')}</span>
          <Cover src={cover || null} className="aspect-[2/3] w-full rounded-md" />
        </div>
      </div>

      {error && <Note note={{ text: error, tone: 'err' }} />}

      <div className="mt-2 flex flex-wrap items-center justify-between gap-2 border-t border-accent/[0.08] pt-4">
        {game &&
          (confirmDelete ? (
            <span className="flex items-center gap-1">
              <span className="mr-1 text-sm text-muted">{t('Удалить игру?')}</span>
              <Button
                variant="danger"
                size="sm"
                disabled={busy}
                onClick={() => void run(() => clubApi.deleteGame(game.id))}
              >
                {t('Удалить')}
              </Button>
              <Button variant="ghost" size="sm" autoFocus onClick={() => setConfirmDelete(false)}>
                {t('Отмена')}
              </Button>
            </span>
          ) : (
            <Button variant="tertiary" disabled={busy} onClick={() => setConfirmDelete(true)}>
              {t('Удалить')}
            </Button>
          ))}
        <span className="ml-auto flex items-center gap-3">
          {issue && <span className="text-xs text-dim">{issue}</span>}
          <Button variant="ghost" disabled={busy} onClick={onCancel}>
            {t('Закрыть')}
          </Button>
          <Button variant="primary" disabled={busy || issue !== null} onClick={() => void save()}>
            {busy ? t('Сохраняем…') : game ? t('Сохранить') : t('Добавить')}
          </Button>
        </span>
      </div>
    </Section>
  );
}

/** Full order: the saved ids that still exist, then games the order does not mention yet, in server order. */
function fullOrder(order: string[], games: AdminGame[]): string[] {
  const ids = new Set(games.map((g) => g.id));
  const kept = order.filter((id) => ids.has(id));
  const seen = new Set(kept);
  return [...kept, ...games.map((g) => g.id).filter((id) => !seen.has(id))];
}

export default function CatalogPage(): JSX.Element {
  const [games, setGames] = useState<AdminGame[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [query, setQuery] = useState('');
  const [editing, setEditing] = useState<{ id: string; text: string } | null>(null);
  const [savingPaths, setSavingPaths] = useState(false);
  /** The game open in the editor: `new` — a new one. */
  const [gameEdit, setGameEdit] = useState<string | null>(null);
  /** «Найти трейлеры»: the games the server searches for (D-97); null — not asked. */
  const [finding, setFinding] = useState<string[] | null>(null);
  const [findBusy, setFindBusy] = useState(false);
  const s = useClubSettings();

  /** D-114: where popular games keep a player's settings; an older server has none. */
  const [presets, setPresets] = useState<SettingsPreset[]>([]);
  useEffect(() => {
    clubApi.gameSettingsPresets().then(
      (r) => setPresets(r.items),
      () => setPresets([]),
    );
  }, []);

  const savePaths = async (): Promise<void> => {
    if (!editing) return;
    setSavingPaths(true);
    try {
      const paths = editing.text
        .split('\n')
        .map((l) => l.trim())
        .filter(Boolean);
      const r = await clubApi.saveGameSettingsPaths(editing.id, paths);
      setGames((list) =>
        list.map((g) =>
          g.id === editing.id ? { ...g, settingsPaths: r.settingsPaths, settingsPathsPreset: false } : g,
        ),
      );
      setEditing(null);
    } catch (e) {
      setError(describe(e));
    } finally {
      setSavingPaths(false);
    }
  };

  const resetPaths = async (): Promise<void> => {
    if (!editing) return;
    setSavingPaths(true);
    try {
      const r = await clubApi.resetGameSettingsPaths(editing.id);
      setGames((list) =>
        list.map((g) =>
          g.id === editing.id
            ? { ...g, settingsPaths: r.settingsPaths, settingsPathsPreset: r.settingsPathsPreset === true }
            : g,
        ),
      );
      setEditing(null);
    } catch (e) {
      setError(describe(e));
    } finally {
      setSavingPaths(false);
    }
  };

  const load = (): Promise<void> =>
    clubApi
      .games()
      .then((r) => setGames(r.items))
      .catch((e: unknown) => setError(describe(e)));

  useEffect(() => {
    void load();
  }, []);

  // While the club server searches for or downloads a trailer, the list follows it.
  const working = games.some((g) => g.trailer?.status === 'searching' || g.trailer?.status === 'downloading');
  useEffect(() => {
    if (!working) return undefined;
    const timer = window.setTimeout(() => void load(), 2000);
    return () => window.clearTimeout(timer);
  }, [working, games]);

  const findTrailers = async (): Promise<void> => {
    setFindBusy(true);
    setError(null);
    try {
      const r = await clubApi.findTrailers();
      setFinding(r.gameIds);
      await load();
    } catch (e) {
      setError(describe(e));
    } finally {
      setFindBusy(false);
    }
  };
  const searched = finding?.map((id) => games.find((g) => g.id === id)?.trailer ?? null) ?? [];
  const stillSearching = searched.filter((tr) => tr?.status === 'searching').length;
  const foundCount = searched.filter((tr) => tr?.status === 'downloading' || tr?.status === 'ready').length;

  const catalog: ClubSettings['catalog'] = s.draft?.catalog ?? { order: [], hidden: [], featured: [] };
  const order = useMemo(() => fullOrder(catalog.order, games), [catalog.order, games]);
  const byId = useMemo(() => new Map(games.map((g) => [g.id, g])), [games]);
  const editingGame = editing ? byId.get(editing.id) : undefined;
  // The preset of the game in the editor: its launcher and app id, as the server matches them (SettingsPresets).
  const editingPreset = editingGame?.launcherAppId
    ? presets.find(
        (p) =>
          p.launcherAppId !== null &&
          p.launcher.toLowerCase() === editingGame.launcher.toLowerCase() &&
          p.launcherAppId.toLowerCase() === (editingGame.launcherAppId ?? '').trim().toLowerCase(),
      )
    : undefined;
  const q = query.trim().toLowerCase();
  const rows = order
    .map((id) => byId.get(id))
    .filter((g): g is AdminGame => g !== undefined && (!q || g.title.toLowerCase().includes(q)));

  const setCatalog = (next: Partial<ClubSettings['catalog']>): void => s.set('catalog', { ...catalog, ...next });
  const toggleIn = (list: string[], id: string, on: boolean): string[] =>
    on ? [...list.filter((x) => x !== id), id] : list.filter((x) => x !== id);
  const move = (id: string, delta: number): void => {
    const i = order.indexOf(id);
    const j = i + delta;
    if (i < 0 || j < 0 || j >= order.length) return;
    const next = [...order];
    [next[i], next[j]] = [next[j] as string, next[i] as string];
    setCatalog({ order: next });
  };
  const openGame = (id: string): void => {
    setEditing(null);
    setGameEdit(id);
  };

  return (
    <OwnerPage>
      <PageHeader
        title={t('Каталог игр')}
        caption={t('Настройка клуба')}
        actions={
          <div className="flex items-center gap-2">
            <span className="relative">
              <SearchIcon
                size={16}
                className="pointer-events-none absolute left-3.5 top-1/2 -translate-y-1/2 text-muted"
              />
              <Input
                type="search"
                className="w-72 pl-10"
                placeholder={t('Поиск')}
                value={query}
                onChange={(e) => setQuery(e.target.value)}
              />
            </span>
            <Button variant="secondary" disabled={findBusy || stillSearching > 0} onClick={() => void findTrailers()}>
              {findBusy || stillSearching > 0 ? t('Ищем трейлеры…') : t('Найти трейлеры')}
            </Button>
            <Button variant="primary" onClick={() => openGame('new')}>
              {t('Добавить игру')}
            </Button>
          </div>
        }
      />
      {error && <Note note={{ text: error, tone: 'err' }} />}
      {s.error && <Note note={{ text: s.error, tone: 'err' }} />}
      {finding && (
        <Note role="status" tone="ok">
          {finding.length === 0
            ? t('У всех игр уже есть трейлер')
            : stillSearching > 0
              ? t('Ищем трейлеры в Steam: проверено {done} из {n}', {
                  done: finding.length - stillSearching,
                  n: finding.length,
                })
              : t('Найдено трейлеров: {found} из {n}. Сервер клуба скачает их сам.', {
                  found: foundCount,
                  n: finding.length,
                })}
        </Note>
      )}

      {gameEdit && (
        <GameEditor
          key={gameEdit}
          game={gameEdit === 'new' ? null : (byId.get(gameEdit) ?? null)}
          clubZones={(s.draft?.zones ?? []).map((z) => z.name)}
          onCancel={() => setGameEdit(null)}
          onChanged={() => void load()}
          onDone={() => {
            setGameEdit(null);
            void load();
          }}
        />
      )}

      {editing && (
        <Section
          variant="solid"
          title={t('Настройки игрока · {title}', { title: byId.get(editing.id)?.title ?? '' })}
          actions={
            <div className="flex gap-2">
              <Button variant="ghost" onClick={() => setEditing(null)} disabled={savingPaths}>
                {t('Отменить')}
              </Button>
              <Button variant="primary" onClick={() => void savePaths()} disabled={savingPaths}>
                {savingPaths ? t('Сохраняем…') : t('Сохранить')}
              </Button>
            </div>
          }
        >
          <p className="max-w-[880px] text-[13px] leading-5 text-dim">
            {t(
              'Файлы и папки, где игра хранит бинды, чувствительность и графику игрока: они сохраняются в аккаунт игрока во время игры и после неё и подтягиваются перед запуском на любом ПК клуба. По одному пути в строке; можно {installPath}, {steamPath}, %LOCALAPPDATA%, %APPDATA%, %USERPROFILE%, %DOCUMENTS%, %SAVEDGAMES% и одну папку «*». Файлы входа лаунчеров (Steam, Riot, Epic, Battle.net) не переносятся никогда.',
            )}
          </p>
          {presets.length > 0 && (
            <div className="flex flex-wrap items-center gap-2">
              <select
                aria-label={t('Шаблоны путей')}
                className={clsx(inputCls, 'w-auto min-w-64')}
                value=""
                onChange={(e) => {
                  const preset = presets.find((p) => p.key === e.target.value);
                  if (preset) setEditing({ ...editing, text: preset.paths.join('\n') });
                }}
              >
                <option value="">{t('Подставить шаблон')}</option>
                {presets.map((p) => (
                  <option key={p.key} value={p.key}>
                    {p.title}
                    {p.verified ? '' : ` · ${t('не проверен')}`}
                  </option>
                ))}
              </select>
              {editingPreset && (
                <Button variant="ghost" onClick={() => void resetPaths()} disabled={savingPaths}>
                  {t('Вернуть шаблон')}
                </Button>
              )}
            </div>
          )}
          {editingPreset && (
            <Note tone={editingPreset.verified ? 'ok' : 'warn'}>
              {editingPreset.paths.length === 0
                ? t('Игра хранит настройки в аккаунте лаунчера — переносить нечего.')
                : [
                    editingGame?.settingsPathsPreset ? t('Сейчас действует шаблон для этой игры.') : '',
                    editingPreset.verified ? '' : t('Путь не проверен на клубном ПК — проверьте после первой игры.'),
                    editingPreset.cloud ? t('Часть настроек игра хранит и в облаке аккаунта лаунчера.') : '',
                  ]
                    .filter(Boolean)
                    .join(' ')}
            </Note>
          )}
          <textarea
            aria-label={t('Пути к настройкам игрока')}
            className={clsx(inputCls, 'h-auto min-h-32 resize-y py-2.5 font-mono leading-relaxed')}
            value={editing.text}
            onChange={(e) => setEditing({ ...editing, text: e.target.value })}
          />
        </Section>
      )}

      <Section bodyClassName="p-2">
        <Table
          rows={rows}
          rowKey={(g) => g.id}
          empty={t('Игры не найдены')}
          columns={[
            {
              key: 'pos',
              title: t('№'),
              width: '3rem',
              num: true,
              render: (g) => <span className="text-muted">{order.indexOf(g.id) + 1}</span>,
            },
            {
              key: 'cover',
              title: t('Обложка'),
              width: '4rem',
              render: (g) => <Cover src={g.coverUrl} className="h-12 w-8 rounded-[6px]" />,
            },
            {
              key: 'title',
              title: t('Название'),
              render: (g) => (
                <button
                  type="button"
                  className={clsx(
                    'focus-ring -mx-1.5 rounded-md px-1.5 py-1 text-left font-medium hover:bg-text/[0.04]',
                    catalog.hidden.includes(g.id) ? 'text-muted' : 'text-hi',
                  )}
                  title={t('Изменить')}
                  onClick={() => openGame(g.id)}
                >
                  {g.title}
                  {g.exePath && (
                    <span className="mt-0.5 block font-mono text-[11.5px] font-normal text-muted">{g.exePath}</span>
                  )}
                  {g.elevationFailure && (
                    <span className="mt-0.5 block text-[11.5px] font-normal text-warning">
                      {t('Нужны права администратора — откройте и включите запуск без них')}
                    </span>
                  )}
                  {g.adminRefusal && (
                    <span className="mt-0.5 block text-[11.5px] font-normal text-warning">
                      {t(
                        'Игроки могут подменить .exe: запуск с правами администратора запрещён — откройте, что сделать',
                      )}
                    </span>
                  )}
                  {(g.advice?.length ?? 0) > 0 && !g.elevationFailure && (
                    <span className="mt-0.5 block text-[11.5px] font-normal text-warning">
                      {t('iCCup настроен так, что онлайн не заработает — откройте, что исправить')}
                    </span>
                  )}
                  {g.earlyExit && !g.elevationFailure && !(g.advice?.length ?? 0) && (
                    <span className="mt-0.5 block text-[11.5px] font-normal text-warning">
                      {t('Закрылась сразу после запуска — откройте, что делать')}
                    </span>
                  )}
                </button>
              ),
            },
            {
              key: 'launcher',
              title: t('Лаунчер'),
              render: (g) => <span className="text-dim">{t(LAUNCHER[g.launcher] ?? g.launcher)}</span>,
            },
            {
              key: 'zones',
              title: t('Зоны'),
              render: (g) =>
                g.zones?.length ? (
                  <span className="text-dim">{g.zones.join(', ')}</span>
                ) : (
                  <span className="text-muted">{t('Все')}</span>
                ),
            },
            {
              key: 'trailer',
              title: t('Ролик'),
              render: (g) => {
                const tr = g.trailer;
                if (tr?.status === 'ready') return <span className="text-text">{t('Есть')}</span>;
                if (tr?.status === 'searching' || tr?.status === 'downloading')
                  return <span className="text-muted">{t('Скачивается…')}</span>;
                if (tr?.status === 'failed' && tr.origin !== 'found')
                  return <span className="text-warning">{t('Ошибка')}</span>;
                return <span className="text-muted">{t('Нет')}</span>;
              },
            },
            {
              key: 'installed',
              title: t('Установлена'),
              render: (g) =>
                g.installed ? (
                  <span className="inline-flex items-center gap-1.5 text-text">
                    <CheckIcon size={15} strokeWidth={2} className="text-accent" />
                    {t('Да')}
                  </span>
                ) : (
                  <span className="text-muted">{t('Нет')}</span>
                ),
            },
            {
              key: 'settings',
              title: t('Настройки игрока'),
              render: (g) => (
                <button
                  type="button"
                  className="focus-ring -mx-2 inline-flex h-9 items-center gap-1.5 rounded-md px-2 text-[13px] font-medium hover:bg-text/[0.04]"
                  onClick={() => {
                    setGameEdit(null);
                    setEditing({ id: g.id, text: g.settingsPaths.join('\n') });
                  }}
                >
                  {g.settingsPaths.length > 0 ? (
                    <>
                      <CheckIcon size={15} strokeWidth={2} className="text-accent" />
                      <span className="text-accent">{g.settingsPathsPreset ? t('Шаблон') : t('Пути заданы')}</span>
                    </>
                  ) : (
                    <span className="text-muted">{t('Не заданы')}</span>
                  )}
                </button>
              ),
            },
            {
              key: 'featured',
              title: t('Рекомендуем'),
              width: '8rem',
              render: (g) => (
                <Toggle
                  checked={catalog.featured.includes(g.id)}
                  onChange={(v) => setCatalog({ featured: toggleIn(catalog.featured, g.id, v) })}
                />
              ),
            },
            {
              key: 'hidden',
              title: t('Скрыть'),
              width: '6rem',
              render: (g) => (
                <Toggle
                  checked={catalog.hidden.includes(g.id)}
                  onChange={(v) => setCatalog({ hidden: toggleIn(catalog.hidden, g.id, v) })}
                />
              ),
            },
            {
              key: 'order',
              title: t('Порядок'),
              width: '6.5rem',
              render: (g) => {
                const i = order.indexOf(g.id);
                return (
                  <div className="flex gap-1">
                    <Button
                      variant="ghost"
                      size="sm"
                      className="w-9 !px-0"
                      aria-label={t('Выше')}
                      disabled={!s.draft || i <= 0}
                      onClick={() => move(g.id, -1)}
                    >
                      <Arrow up />
                    </Button>
                    <Button
                      variant="ghost"
                      size="sm"
                      className="w-9 !px-0"
                      aria-label={t('Ниже')}
                      disabled={!s.draft || i >= order.length - 1}
                      onClick={() => move(g.id, 1)}
                    >
                      <Arrow up={false} />
                    </Button>
                  </div>
                );
              },
            },
            {
              key: 'edit',
              title: '',
              width: '6.5rem',
              render: (g) => (
                <Button variant="ghost" size="sm" onClick={() => openGame(g.id)}>
                  {t('Изменить')}
                </Button>
              ),
            },
          ]}
        />
      </Section>

      <SaveBar
        dirty={s.dirty}
        saving={s.saving}
        label={t('Каталог изменён')}
        onReset={s.reset}
        onSave={() => void s.save()}
      />
    </OwnerPage>
  );
}
