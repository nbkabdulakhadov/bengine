import { useEffect, useRef } from 'react';
import type { RunState } from '../api/client';
import { useDesigner } from '../state/store';
import { useRun } from '../state/run';

const LANGUAGE_LABELS: Record<string, string> = {
  CSharp: 'C#',
  Go: 'Go',
  Rust: 'Rust',
  TypeScript: 'TypeScript',
  Python: 'Python',
  Php: 'PHP',
};

const PROVIDER_LABELS: Record<string, string> = {
  PostgreSql: 'PostgreSQL',
  SqlServer: 'SQL Server',
  MySql: 'MySQL',
  Sqlite: 'SQLite',
  Oracle: 'Oracle',
};

const STATE_LABELS: Record<RunState, string> = {
  Preparing: 'Tayyorlanmoqda…',
  Running: 'Ishlayapti',
  Failed: 'Xato',
  Stopped: "To'xtatilgan",
};

const DEFAULT_PORTS: Record<string, number> = { PostgreSql: 5432, SqlServer: 1433, MySql: 3306, Oracle: 1521 };

/** Generates the schema's API in a language, downloads it, or runs it and shows its log. */
export function RunPanel() {
  const runner = useRun();
  const flows = useDesigner((s) => s.flows);
  const tables = useDesigner((s) => s.tables);
  const logEnd = useRef<HTMLDivElement>(null);
  const { targets, targetsError, loadTargets } = runner;

  useEffect(() => {
    if (!targets) {
      void loadTargets();
    }
  }, [targets, loadTargets]);

  useEffect(() => {
    logEnd.current?.scrollIntoView({ block: 'end' });
  }, [runner.log.length]);

  if (targetsError) {
    return (
      <div className="runpanel">
        <p className="warn">Bengine.Api bilan bog'lanib bo'lmadi: {targetsError}</p>
        <p className="muted small">
          API generatsiya qilish va ishga tushirish backend orqali bo'ladi: <code>dotnet run --project src/Bengine.Api</code>
        </p>
        <button onClick={() => void loadTargets()}>Qayta urinish</button>
      </div>
    );
  }

  if (!targets) {
    return <p className="muted">Yuklanmoqda…</p>;
  }

  const target = targets.find((t) => t.language === runner.language) ?? targets[0];
  const providers = target?.providers ?? [];
  const provider = providers.includes(runner.provider) ? runner.provider : providers[0];
  const ready = target != null && provider != null;
  const active = runner.run != null && (runner.run.state === 'Preparing' || runner.run.state === 'Running');
  const url = runner.run?.state === 'Running' ? runner.run.url : null;
  const tableName = (id: string) => tables.find((t) => t.id === id)?.name ?? '?';

  const setDatabase = (patch: Partial<typeof runner.database>) => runner.choose({ database: { ...runner.database, ...patch } });

  return (
    <div className="runpanel">
      <p className="muted small">
        Sxemadagi flowlardan tanlangan tilda to'liq backend API generatsiya qilinadi. Uni yuklab olish yoki shu yerda ishga
        tushirish mumkin.
      </p>

      <div className="row">
        <label>Til</label>
        <select value={target?.language} onChange={(e) => runner.choose({ language: e.target.value })}>
          {targets.map((t) => (
            <option key={t.language} value={t.language} disabled={t.providers.length === 0}>
              {LANGUAGE_LABELS[t.language] ?? t.language} · {t.framework}
              {t.providers.length === 0 ? ' (tez orada)' : ''}
            </option>
          ))}
        </select>
      </div>
      <div className="row">
        <label>Baza</label>
        <select value={provider} disabled={!ready} onChange={(e) => runner.choose({ provider: e.target.value })}>
          {providers.map((p) => (
            <option key={p} value={p}>
              {PROVIDER_LABELS[p] ?? p}
            </option>
          ))}
        </select>
      </div>

      {ready && provider !== 'Sqlite' && (
        <div className="col">
          <span className="muted small">{PROVIDER_LABELS[provider]} serveri</span>
          <div className="row">
            <input
              className="grow"
              placeholder="host (localhost)"
              value={runner.database.host ?? ''}
              onChange={(e) => setDatabase({ host: e.target.value || undefined })}
            />
            <input
              type="number"
              placeholder={String(DEFAULT_PORTS[provider] ?? '')}
              value={runner.database.port ?? ''}
              onChange={(e) => setDatabase({ port: e.target.value ? Number(e.target.value) : undefined })}
            />
          </div>
          <div className="row">
            <input
              className="grow"
              placeholder={provider === 'Oracle' ? 'service (FREEPDB1)' : 'database'}
              value={runner.database.name ?? ''}
              onChange={(e) => setDatabase({ name: e.target.value || undefined })}
            />
          </div>
          <div className="row">
            <input
              className="grow"
              placeholder="user"
              value={runner.database.user ?? ''}
              onChange={(e) => setDatabase({ user: e.target.value || undefined })}
            />
            <input
              className="grow"
              type="password"
              placeholder="password"
              value={runner.database.password ?? ''}
              onChange={(e) => setDatabase({ password: e.target.value || undefined })}
            />
          </div>
          <p className="muted small">Jadvallar bo'lmasa, API ishga tushganda ularni yaratadi.</p>
        </div>
      )}
      {ready && provider === 'Sqlite' && (
        <p className="muted small">SQLite fayli run papkasida turadi; sxema o'zgarsa, baza qaytadan yaratiladi.</p>
      )}
      {target && !target.available && (
        <p className="warn small">
          Ishga tushirish uchun backend turgan joyda <code>{target.tool}</code> kerak. Kodni yuklab olish baribir ishlaydi.
        </p>
      )}

      <div className="row">
        <button
          className="primary"
          disabled={!ready || runner.busy || flows.length === 0 || !target?.available}
          onClick={() => void runner.start()}
        >
          {active ? 'Qayta ishga tushirish' : 'Ishga tushirish'}
        </button>
        <button disabled={!active} onClick={() => void runner.stop()}>
          To'xtatish
        </button>
        <button disabled={!ready || runner.busy || flows.length === 0} onClick={() => void runner.download()}>
          Kodni yuklab olish
        </button>
      </div>
      {flows.length === 0 && (
        <p className="muted small">Sxemada flow yo'q: Flow tabida jadval uchun «CRUD yaratish»ni bosing.</p>
      )}

      {runner.run && (
        <div className="run-status">
          <span className={`state state--${runner.run.state.toLowerCase()}`}>{STATE_LABELS[runner.run.state]}</span>
          <span className="muted small">
            {LANGUAGE_LABELS[runner.run.language] ?? runner.run.language} · {PROVIDER_LABELS[runner.run.provider] ?? runner.run.provider}
          </span>
          {url && (
            <a href={url} target="_blank" rel="noreferrer" className="mono">
              {url}
            </a>
          )}
        </div>
      )}
      {runner.run?.error && <p className="warn small">{runner.run.error}</p>}

      {flows.length > 0 && (
        <>
          <div className="section">
            <span>Endpointlar</span>
          </div>
          <ul className="endpoints">
            {flows.map((f) => {
              const link = url && f.method === 'Get' && !f.route.includes('{') ? url.replace(/\/$/, '') + f.route : null;
              return (
                <li key={f.id}>
                  <span className={`verb verb--${f.method.toLowerCase()}`}>{f.method.toUpperCase()}</span>
                  {link ? (
                    <a className="route" href={link} target="_blank" rel="noreferrer">
                      {f.route}
                    </a>
                  ) : (
                    <span className="route">{f.route}</span>
                  )}
                  <span className="muted small">{tableName(f.tableId)}</span>
                </li>
              );
            })}
          </ul>
        </>
      )}

      {runner.log.length > 0 && (
        <>
          <div className="section">
            <span>Log</span>
          </div>
          <pre className="runlog">
            {runner.log.join('\n')}
            <div ref={logEnd} />
          </pre>
        </>
      )}
    </div>
  );
}
