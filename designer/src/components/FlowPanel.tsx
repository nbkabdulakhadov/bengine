import { useState } from 'react';
import { crudFlows } from '../api/client';
import type { FlowStepKind, FlowValueSource, HttpVerb } from '../schema/contract';
import { FLOW_DATA_STEPS, FLOW_STEP_KINDS, FLOW_VALUE_SOURCES, HTTP_VERBS } from '../schema/enums';
import { flowsFromDtos, toSchemaDocument } from '../state/mapping';
import { useDesigner, type EditorColumn, type EditorFlow, type EditorFlowStep, type EditorTable } from '../state/store';
import { toast } from '../state/toast';

const STEP_LABELS: Record<FlowStepKind, string> = {
  Validate: 'Tekshirish',
  List: "Ro'yxat",
  Find: 'Topish',
  Insert: "Qo'shish",
  Update: 'Yangilash',
  Delete: "O'chirish",
  Return: 'Javob',
};

const num = (value: string): number | undefined => {
  const v = value.trim();
  return v === '' ? undefined : Number(v);
};

/** A column a request can write: the database gives an identity's or a computed column's value. */
const isWritable = (column: EditorColumn) => !column.isIdentity && column.generated.kind === 'None';

/** The flows of the selected table: the business logic its API runs. */
export function FlowPanel() {
  const table = useDesigner((s) => s.tables.find((t) => t.id === s.selectedTableId) ?? null);
  const tables = useDesigner((s) => s.tables);
  const flows = useDesigner((s) => s.flows);
  const selectTable = useDesigner((s) => s.selectTable);
  const addFlow = useDesigner((s) => s.addFlow);
  const addFlows = useDesigner((s) => s.addFlows);
  const [busy, setBusy] = useState(false);

  // Adds the CRUD flows of the given tables, as the backend's template builds them; a flow whose name is taken is kept as it is.
  const createCrud = async (targets: EditorTable[]) => {
    setBusy(true);
    try {
      const state = useDesigner.getState();
      const doc = toSchemaDocument(state);
      const dtos = (await Promise.all(targets.map((t) => crudFlows(doc, t.name, t.schema)))).flat();
      const taken = new Set(state.flows.map((f) => f.name));
      const fresh = flowsFromDtos(dtos, state.tables).filter((f) => !taken.has(f.name));
      addFlows(fresh);
      const kept = dtos.length - fresh.length;
      toast.success(`${fresh.length} ta flow qo'shildi`, kept > 0 ? [`${kept} tasi avvaldan bor edi`] : []);
    } catch (error) {
      toast.error('CRUD yaratilmadi', [(error as Error).message, 'Bengine.Api ishlab turganini tekshiring.']);
    } finally {
      setBusy(false);
    }
  };

  const own = table ? flows.filter((f) => f.tableId === table.id) : [];

  return (
    <div className="flows">
      <p className="muted small">
        Flow — biznes-mantiq: so'rov (method + route) va jadval ustida bajariladigan qadamlar. API shulardan generatsiya
        qilinadi.
      </p>
      <div className="row">
        <label>Jadval</label>
        <select value={table?.id ?? ''} onChange={(e) => selectTable(e.target.value || null)}>
          <option value="">— tanlang —</option>
          {tables.map((t) => (
            <option key={t.id} value={t.id}>
              {t.name} ({flows.filter((f) => f.tableId === t.id).length})
            </option>
          ))}
        </select>
      </div>
      <div className="row">
        <button disabled={busy || tables.length === 0} onClick={() => void createCrud(tables)}>
          Barcha jadvallarga CRUD
        </button>
        <span className="muted small">{flows.length} ta flow</span>
      </div>

      {!table && <p className="muted">Flowlarini ko'rish va tahrirlash uchun jadvalni tanlang.</p>}
      {table && (
        <>
          <div className="section">
            <span>{table.name} flowlari</span>
            <div className="row-inline">
              <button disabled={busy} onClick={() => void createCrud([table])}>
                CRUD yaratish
              </button>
              <button onClick={() => addFlow(table.id)}>+ flow</button>
            </div>
          </div>
          {own.length === 0 && <p className="muted">Hali flow yo'q. «CRUD yaratish» jadvalga 5 ta tayyor flow qo'shadi.</p>}
          {own.map((flow) => (
            <FlowCard key={flow.id} flow={flow} table={table} />
          ))}
        </>
      )}
    </div>
  );
}

function FlowCard({ flow, table }: { flow: EditorFlow; table: EditorTable }) {
  const updateFlow = useDesigner((s) => s.updateFlow);
  const removeFlow = useDesigner((s) => s.removeFlow);
  const addFlowStep = useDesigner((s) => s.addFlowStep);
  const [kind, setKind] = useState<FlowStepKind>('Validate');
  const [open, setOpen] = useState(false);
  const dataSteps = flow.steps.filter((s) => FLOW_DATA_STEPS.has(s.kind)).length;
  const endsWithReturn = flow.steps.length > 0 && flow.steps[flow.steps.length - 1].kind === 'Return';

  return (
    <details className="col flow" open={open} onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary>
        <span className={`verb verb--${flow.method.toLowerCase()}`}>{flow.method.toUpperCase()}</span>
        <span className="route">{flow.route}</span>
        <span className="muted flow__name">{flow.name}</span>
      </summary>
      <div className="row">
        <label>Nomi</label>
        <input className="grow" value={flow.name} onChange={(e) => updateFlow(flow.id, { name: e.target.value })} />
        <button className="danger" title="Flowni o'chirish" onClick={() => removeFlow(flow.id)}>
          ✕
        </button>
      </div>
      <div className="row">
        <select value={flow.method} onChange={(e) => updateFlow(flow.id, { method: e.target.value as HttpVerb })}>
          {HTTP_VERBS.map((v) => (
            <option key={v} value={v}>
              {v.toUpperCase()}
            </option>
          ))}
        </select>
        <input
          className="grow mono"
          value={flow.route}
          placeholder="/users/{id}"
          onChange={(e) => updateFlow(flow.id, { route: e.target.value })}
        />
      </div>

      <div className="steps">
        {flow.steps.map((step, i) => (
          <StepEditor key={step.id} flow={flow} step={step} index={i} table={table} />
        ))}
      </div>
      {dataSteps !== 1 && (
        <p className="warn small">Flow jadval bilan bitta ish qiladi: List, Find, Insert, Update yoki Delete.</p>
      )}
      {!endsWithReturn && <p className="warn small">Oxirgi qadam — Javob (Return).</p>}

      <div className="row">
        <select value={kind} onChange={(e) => setKind(e.target.value as FlowStepKind)}>
          {FLOW_STEP_KINDS.map((k) => (
            <option key={k} value={k}>
              {STEP_LABELS[k]} ({k})
            </option>
          ))}
        </select>
        <button onClick={() => addFlowStep(flow.id, kind)}>+ qadam</button>
      </div>
    </details>
  );
}

function StepEditor({ flow, step, index, table }: { flow: EditorFlow; step: EditorFlowStep; index: number; table: EditorTable }) {
  const update = useDesigner((s) => s.updateFlowStep);
  const remove = useDesigner((s) => s.removeFlowStep);
  const move = useDesigner((s) => s.moveFlowStep);
  const patch = (p: Partial<EditorFlowStep>) => update(flow.id, step.id, p);
  const routeParameters = [...flow.route.matchAll(/\{([^}/]+)\}/g)].map((m) => m[1]);

  const writable = table.columns.filter(isWritable);
  const writes = step.kind === 'Insert' || step.kind === 'Update';
  const matches = step.kind === 'Find' || step.kind === 'Update' || step.kind === 'Delete';

  return (
    <div className="step">
      <div className="step__head">
        <span className="step__index">{index + 1}</span>
        <strong>{STEP_LABELS[step.kind]}</strong>
        <span className="muted">{step.kind}</span>
        <span className="grow" />
        <button className="icon" title="Yuqoriga" disabled={index === 0} onClick={() => move(flow.id, step.id, -1)}>
          ↑
        </button>
        <button
          className="icon"
          title="Pastga"
          disabled={index === flow.steps.length - 1}
          onClick={() => move(flow.id, step.id, 1)}
        >
          ↓
        </button>
        <button className="icon danger" title="Qadamni o'chirish" onClick={() => remove(flow.id, step.id)}>
          ✕
        </button>
      </div>

      {step.kind === 'Validate' && (
        <ColumnPicker
          label="Tekshiriladigan maydonlar"
          columns={writable}
          selected={step.fieldIds}
          onChange={(fieldIds) => patch({ fieldIds })}
        />
      )}

      {writes && (
        <ColumnPicker
          label="Yoziladigan maydonlar (body)"
          columns={writable}
          selected={step.fieldIds}
          onChange={(fieldIds) => patch({ fieldIds })}
        />
      )}

      {matches && (
        <MatchEditor flowId={flow.id} step={step} columns={table.columns} routeParameters={routeParameters} />
      )}

      {step.kind === 'List' && (
        <>
          <ColumnPicker
            label="Filtrlar (?ustun=qiymat)"
            columns={table.columns}
            selected={step.filterIds}
            onChange={(filterIds) => patch({ filterIds })}
          />
          <ColumnPicker
            label="Saralash (?sort=ustun, -ustun)"
            columns={table.columns}
            selected={step.sortIds}
            onChange={(sortIds) => patch({ sortIds })}
          />
          <div className="row">
            <label>Sahifa</label>
            <input
              type="number"
              min={1}
              max={1000}
              value={step.pageSize ?? ''}
              onChange={(e) => patch({ pageSize: num(e.target.value) })}
            />
            <span className="muted small">qator</span>
          </div>
        </>
      )}

      {step.kind === 'Return' && (
        <div className="row">
          <label>Status</label>
          <input
            type="number"
            min={100}
            max={599}
            value={step.status ?? ''}
            onChange={(e) => patch({ status: num(e.target.value) })}
          />
          <span className="muted small">
            {step.status === 201 ? 'Created' : step.status === 204 ? 'No Content' : step.status === 200 ? 'OK' : ''}
          </span>
        </div>
      )}
    </div>
  );
}

function ColumnPicker({
  label,
  columns,
  selected,
  onChange,
}: {
  label: string;
  columns: EditorColumn[];
  selected: string[];
  onChange: (ids: string[]) => void;
}) {
  const toggle = (id: string, on: boolean) =>
    // Keep the table's column order, whatever order they were ticked in.
    onChange(columns.filter((c) => (c.id === id ? on : selected.includes(c.id))).map((c) => c.id));

  return (
    <div className="picker">
      <span className="muted small">{label}</span>
      <div className="index-cols">
        {columns.map((c) => (
          <label key={c.id}>
            <input type="checkbox" checked={selected.includes(c.id)} onChange={(e) => toggle(c.id, e.target.checked)} />
            {c.name}
          </label>
        ))}
        {columns.length === 0 && <span className="muted small">mos ustun yo'q</span>}
      </div>
    </div>
  );
}

function MatchEditor({
  flowId,
  step,
  columns,
  routeParameters,
}: {
  flowId: string;
  step: EditorFlowStep;
  columns: EditorColumn[];
  routeParameters: string[];
}) {
  const update = useDesigner((s) => s.updateFlowStep);
  const setMatch = (match: EditorFlowStep['match']) => update(flowId, step.id, { match });
  const first = columns[0];

  return (
    <div className="picker">
      <span className="muted small">Qaysi qator: ustun = so'rovdagi qiymat</span>
      {step.match.map((m) => (
        <div key={m.id} className="row">
          <select
            value={m.columnId}
            onChange={(e) => setMatch(step.match.map((x) => (x.id === m.id ? { ...x, columnId: e.target.value } : x)))}
          >
            {columns.map((c) => (
              <option key={c.id} value={c.id}>
                {c.name}
              </option>
            ))}
          </select>
          <span>=</span>
          <select
            value={m.source}
            onChange={(e) =>
              setMatch(step.match.map((x) => (x.id === m.id ? { ...x, source: e.target.value as FlowValueSource } : x)))
            }
          >
            {FLOW_VALUE_SOURCES.map((s) => (
              <option key={s} value={s}>
                {s}
              </option>
            ))}
          </select>
          <input
            className={m.source === 'Route' && !routeParameters.includes(m.name) ? 'mono invalid' : 'mono'}
            value={m.name}
            title={m.source === 'Route' ? `Route parametrlari: ${routeParameters.join(', ') || "yo'q"}` : undefined}
            onChange={(e) => setMatch(step.match.map((x) => (x.id === m.id ? { ...x, name: e.target.value } : x)))}
          />
          <button className="icon danger" onClick={() => setMatch(step.match.filter((x) => x.id !== m.id))}>
            ✕
          </button>
        </div>
      ))}
      {first && (
        <button
          className="link"
          onClick={() =>
            setMatch([
              ...step.match,
              { id: crypto.randomUUID(), columnId: first.id, source: 'Route', name: routeParameters[0] ?? first.name },
            ])
          }
        >
          + shart
        </button>
      )}
    </div>
  );
}
