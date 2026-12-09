import type { FlowDto, SchemaDocument } from '../schema/contract';

export interface SqlResult {
  provider: string;
  valid: boolean;
  messages: { severity: string | number; code: string; message: string; path: string }[];
  sql: string;
}

export interface CodeResult {
  language: string;
  code: string;
}

export interface ImportSqlResult {
  /** The provider whose dialect the SQL was parsed as. */
  dialect: string;
  /** True when the dialect was auto-detected rather than supplied. */
  detected: boolean;
  /** Number of tables recovered from the SQL. */
  tableCount: number;
  /** The reconstructed schema.json document. */
  schema: SchemaDocument;
}

/** An error the backend answered with, and the validation messages it gave, if any. */
export class ApiError extends Error {
  constructor(
    message: string,
    readonly messages: string[] = [],
  ) {
    super(message);
  }
}

async function failure(response: Response): Promise<ApiError> {
  const detail = (await response.json().catch(() => null)) as {
    error?: string;
    messages?: { message: string; path?: string }[];
  } | null;
  return new ApiError(
    detail?.error ?? `Request failed (${response.status})`,
    (detail?.messages ?? []).map((m) => (m.path ? `${m.path}: ${m.message}` : m.message)),
  );
}

async function send(method: string, path: string, body?: unknown): Promise<Response> {
  const response = await fetch(path, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    throw await failure(response);
  }
  return response;
}

async function postJson<T>(path: string, body: unknown): Promise<T> {
  return (await (await send('POST', path, body)).json()) as T;
}

const post = <T>(path: string, doc: SchemaDocument): Promise<T> => postJson<T>(path, doc);

/** Generates provider DDL from the Bengine backend. */
export const generateSql = (provider: string, doc: SchemaDocument): Promise<SqlResult> =>
  post<SqlResult>(`/api/generate/sql/${provider}`, doc);

/** Generates language models from the Bengine backend. */
export const generateCode = (language: string, doc: SchemaDocument): Promise<CodeResult> =>
  post<CodeResult>(`/api/generate/code/${language}`, doc);

/**
 * Parses raw SQL DDL into a schema.json document via the local Bengine backend.
 * Pass `'auto'` to have the backend detect the dialect, or a provider name to
 * force it.
 */
export const importSql = (sql: string, dialect: string): Promise<ImportSqlResult> =>
  postJson<ImportSqlResult>('/api/import/sql', { sql, dialect });

// --- Flows and generated APIs ---

/** A language the backend can generate an API in. */
export interface ApiTarget {
  language: string;
  framework: string;
  /** The program the API needs where the backend runs (dotnet, go, …). */
  tool: string;
  /** Whether that program is installed there. */
  available: boolean;
  /** The databases its API can talk to; empty while its generator is not written. */
  providers: string[];
}

export type RunState = 'Preparing' | 'Running' | 'Failed' | 'Stopped';

/** A run of a generated API, with the log lines from the requested one on. */
export interface RunSnapshot {
  id: string;
  language: string;
  provider: string;
  framework: string;
  state: RunState;
  url: string | null;
  error: string | null;
  log: string[];
  /** The line to ask from next time. */
  next: number;
}

/** The database a run talks to (not SQLite, which lives in the run's folder). */
export interface RunDatabase {
  host?: string;
  port?: number;
  name?: string;
  user?: string;
  password?: string;
}

/** Lists the languages the backend generates APIs in. */
export const apiTargets = async (): Promise<ApiTarget[]> =>
  (await (await send('GET', '/api/targets')).json()) as ApiTarget[];

/** Gets the CRUD flows of one table of the document, built by the backend's template. */
export const crudFlows = async (doc: SchemaDocument, table: string, schema?: string): Promise<FlowDto[]> => {
  const query = schema ? `?schema=${encodeURIComponent(schema)}` : '';
  return (await postJson<{ flows: FlowDto[] }>(`/api/flows/crud/${encodeURIComponent(table)}${query}`, doc)).flows;
};

/** Generates the API project and returns it as a zip. */
export const generateApi = async (language: string, provider: string, doc: SchemaDocument): Promise<Blob> =>
  (await send('POST', `/api/generate/api/${language}/${provider}`, doc)).blob();

/** Generates the API and starts it; the run is Preparing while it builds. */
export const startRun = (language: string, provider: string, doc: SchemaDocument, database?: RunDatabase): Promise<RunSnapshot> =>
  postJson<RunSnapshot>(`/api/runs/${language}/${provider}`, { schema: doc, database });

/** Reads a run, with its log from line `from` on. */
export const readRun = async (id: string, from: number): Promise<RunSnapshot> =>
  (await (await send('GET', `/api/runs/${id}?from=${from}`)).json()) as RunSnapshot;

/** Stops a run. */
export const stopRun = async (id: string): Promise<RunSnapshot> =>
  (await (await send('DELETE', `/api/runs/${id}`)).json()) as RunSnapshot;
