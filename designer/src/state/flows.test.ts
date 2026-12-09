import { beforeEach, describe, expect, it } from 'vitest';
import type { FlowDto, SchemaDocument } from '../schema/contract';
import { fromSchemaDocument, toSchemaDocument } from './mapping';
import { useDesigner } from './store';

// The users CRUD flows as the backend's template writes them (a subset).
const flows: FlowDto[] = [
  {
    name: 'users.list',
    table: 'users',
    tableSchema: 'public',
    trigger: { method: 'Get', route: '/users' },
    steps: [
      { kind: 'List', filters: ['email', 'age'], sorts: ['email'], pageSize: 50 },
      { kind: 'Return', status: 200 },
    ],
  },
  {
    name: 'users.update',
    table: 'users',
    tableSchema: 'public',
    trigger: { method: 'Put', route: '/users/{id}' },
    steps: [
      { kind: 'Validate', fields: ['email', 'age'] },
      { kind: 'Update', fields: ['email', 'age'], match: [{ column: 'id', value: { source: 'Route', name: 'id' } }] },
      { kind: 'Return', status: 200 },
    ],
  },
];

const doc: SchemaDocument = {
  name: 'shop',
  tables: [
    {
      name: 'users',
      schema: 'public',
      columns: [
        { name: 'id', type: { dataType: 'BigInt' }, nullability: 'NotNull', identity: { strategy: 'Identity' } },
        { name: 'email', type: { dataType: 'VarChar', length: 320 }, nullability: 'NotNull' },
        { name: 'age', type: { dataType: 'Integer' }, nullability: 'Nullable' },
      ],
      primaryKey: { name: 'pk_users', columnNames: ['id'] },
    },
  ],
  flows,
};

describe('flows', () => {
  beforeEach(() => {
    useDesigner.getState().replaceAll(fromSchemaDocument(doc));
  });

  it('round-trip through the editor state', () => {
    expect(toSchemaDocument(useDesigner.getState()).flows).toEqual(flows);
  });

  it('follow a renamed table and column', () => {
    const state = useDesigner.getState();
    const users = state.tables[0];
    state.updateTable(users.id, { name: 'members' });
    state.updateColumn(users.id, users.columns[1].id, { name: 'mail' });

    const out = toSchemaDocument(useDesigner.getState()).flows!;
    expect(out[0].table).toBe('members');
    expect(out[0].steps[0].filters).toEqual(['mail', 'age']);
    expect(out[1].steps[1].fields).toEqual(['mail', 'age']);
  });

  it('lose a removed column from every step', () => {
    const state = useDesigner.getState();
    const users = state.tables[0];
    state.removeColumn(users.id, users.columns[2].id);

    const out = toSchemaDocument(useDesigner.getState()).flows!;
    expect(out[0].steps[0].filters).toEqual(['email']);
    expect(out[1].steps[0].fields).toEqual(['email']);
  });

  it('go with their table', () => {
    const state = useDesigner.getState();
    state.removeTable(state.tables[0].id);

    expect(useDesigner.getState().flows).toEqual([]);
    expect(toSchemaDocument(useDesigner.getState()).flows).toBeUndefined();
  });

  it('add a step before the closing Return, and move it', () => {
    const state = useDesigner.getState();
    const list = state.flows[0];
    state.addFlowStep(list.id, 'Validate');

    let steps = useDesigner.getState().flows[0].steps;
    expect(steps.map((s) => s.kind)).toEqual(['List', 'Validate', 'Return']);

    useDesigner.getState().moveFlowStep(list.id, steps[1].id, -1);
    steps = useDesigner.getState().flows[0].steps;
    expect(steps.map((s) => s.kind)).toEqual(['Validate', 'List', 'Return']);
  });

  it('load from a snapshot saved before flows existed', () => {
    const { flows: _ignored, ...old } = fromSchemaDocument(doc);
    useDesigner.getState().replaceAll(old as never);

    expect(useDesigner.getState().flows).toEqual([]);
  });
});
