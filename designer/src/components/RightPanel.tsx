import { useState } from 'react';
import { FlowPanel } from './FlowPanel';
import { Inspector } from './Inspector';
import { RunPanel } from './RunPanel';
import { SchemaObjects } from './SchemaObjects';

type Tab = 'table' | 'objects' | 'flows' | 'run';

const TABS: { id: Tab; label: string }[] = [
  { id: 'table', label: 'Jadval' },
  { id: 'objects', label: 'Obyektlar' },
  { id: 'flows', label: 'Flow' },
  { id: 'run', label: 'Run' },
];

/** Tabbed right dock: table inspector, schema-level objects, the table's flows, and running the API. */
export function RightPanel() {
  const [tab, setTab] = useState<Tab>('table');

  return (
    <div className="rightpanel">
      <div className="tabs">
        {TABS.map((t) => (
          <button key={t.id} className={tab === t.id ? 'tab active' : 'tab'} onClick={() => setTab(t.id)}>
            {t.label}
          </button>
        ))}
      </div>
      <div className="rightpanel__body">
        {tab === 'table' && <Inspector />}
        {tab === 'objects' && <SchemaObjects />}
        {tab === 'flows' && <FlowPanel />}
        {tab === 'run' && <RunPanel />}
      </div>
    </div>
  );
}
