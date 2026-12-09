import { create } from 'zustand';
import {
  ApiError,
  apiTargets,
  generateApi,
  readRun,
  startRun,
  stopRun,
  type ApiTarget,
  type RunDatabase,
  type RunSnapshot,
} from '../api/client';
import { toSchemaDocument } from './mapping';
import { useDesigner } from './store';
import { toast } from './toast';

const SETTINGS_KEY = 'bengine-designer-run';
const MAX_LOG = 2000;
const POLL_MS = 1000;

/** What is kept between visits: the chosen language and database, and where it runs (never the password). */
interface RunSettings {
  language: string;
  provider: string;
  database: RunDatabase;
}

interface RunStore extends RunSettings {
  targets: ApiTarget[] | null;
  targetsError: string | null;
  run: RunSnapshot | null;
  log: string[];
  busy: boolean;

  loadTargets: () => Promise<void>;
  choose: (patch: Partial<RunSettings>) => void;
  start: () => Promise<void>;
  stop: () => Promise<void>;
  download: () => Promise<void>;
}

const loadSettings = (): RunSettings => {
  try {
    const saved = JSON.parse(localStorage.getItem(SETTINGS_KEY) ?? 'null') as RunSettings | null;
    if (saved) {
      return { ...saved, database: { ...saved.database, password: undefined } };
    }
  } catch {
    // Unreadable settings — start from the defaults.
  }
  return { language: 'CSharp', provider: 'Sqlite', database: {} };
};

const saveSettings = ({ language, provider, database }: RunSettings) => {
  try {
    localStorage.setItem(SETTINGS_KEY, JSON.stringify({ language, provider, database: { ...database, password: undefined } }));
  } catch {
    // Storage may be unavailable — the settings last until the page closes.
  }
};

let timer: ReturnType<typeof setTimeout> | undefined;

const reportError = (title: string, error: unknown) => {
  const lines = error instanceof ApiError ? [error.message, ...error.messages] : [(error as Error).message];
  toast.error(title, lines);
};

/** The generated API the designer runs: one at a time, polled for its state and log. */
export const useRun = create<RunStore>((set, get) => {
  const poll = async () => {
    const run = get().run;
    if (!run || (run.state !== 'Preparing' && run.state !== 'Running')) {
      return;
    }
    try {
      const next = await readRun(run.id, run.next);
      if (get().run?.id !== run.id) {
        return;
      }
      set((s) => ({ run: next, log: [...s.log, ...next.log].slice(-MAX_LOG) }));
      if (run.state === 'Preparing' && next.state === 'Running') {
        toast.success('API ishga tushdi', [next.url ?? '']);
      } else if (next.state === 'Failed') {
        toast.error('API ishga tushmadi', [next.error ?? '']);
      }
    } catch (error) {
      // The backend restarted or went away: the run is gone with it.
      set((s) => ({ run: s.run ? { ...s.run, state: 'Failed', error: (error as Error).message } : null }));
      return;
    }
    timer = setTimeout(() => void poll(), POLL_MS);
  };

  return {
    ...loadSettings(),
    targets: null,
    targetsError: null,
    run: null,
    log: [],
    busy: false,

    loadTargets: async () => {
      try {
        const targets = await apiTargets();
        set({ targets, targetsError: null });
      } catch (error) {
        set({ targets: null, targetsError: (error as Error).message });
      }
    },

    choose: (patch) => {
      set(patch);
      saveSettings(get());
    },

    start: async () => {
      const { language, provider, database, run } = get();
      clearTimeout(timer);
      set({ busy: true });
      try {
        if (run && (run.state === 'Preparing' || run.state === 'Running')) {
          await stopRun(run.id).catch(() => undefined);
        }
        const doc = toSchemaDocument(useDesigner.getState());
        const started = await startRun(language, provider, doc, provider === 'Sqlite' ? undefined : database);
        set({ run: started, log: started.log });
        timer = setTimeout(() => void poll(), POLL_MS);
      } catch (error) {
        reportError('API ishga tushirilmadi', error);
      } finally {
        set({ busy: false });
      }
    },

    stop: async () => {
      const run = get().run;
      clearTimeout(timer);
      if (!run) {
        return;
      }
      try {
        const stopped = await stopRun(run.id);
        set((s) => ({ run: { ...stopped, log: [] }, log: [...s.log, ...stopped.log].slice(-MAX_LOG) }));
      } catch (error) {
        reportError("API to'xtatilmadi", error);
      }
    },

    download: async () => {
      const { language, provider } = get();
      set({ busy: true });
      try {
        const doc = toSchemaDocument(useDesigner.getState());
        const zip = await generateApi(language, provider, doc);
        const url = URL.createObjectURL(zip);
        const link = document.createElement('a');
        link.href = url;
        link.download = `${doc.name || 'schema'}-api-${language.toLowerCase()}-${provider.toLowerCase()}.zip`;
        link.click();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        toast.success('API kodi yuklandi', [link.download]);
      } catch (error) {
        reportError('API kodi generatsiya qilinmadi', error);
      } finally {
        set({ busy: false });
      }
    },
  };
});
