// ═══════════════════════════════════════════════════════════
// Decision Router Service — browser client for the /api/decision-router
// surface: one persisted config document (entity schema + LLM decision
// contract + first-match-wins routes), idempotent EAV ingest keyed by the
// row-key attribute, batch decide (optional LLM decision + synchronous
// flow execution) and a dry-run test. The config persists server-side;
// this client only shuttles JSON.
// ═══════════════════════════════════════════════════════════

export interface RouterEntityAttribute {
  name: string;
  type: string;
  description?: string;
}

export interface RouterEntity {
  /** EAV domain name the router ingests into and decides over. */
  name: string;
  /** Entity attribute used as the idempotency key on ingest. */
  rowKeyAttribute: string;
  attributes: RouterEntityAttribute[];
}

export type DecisionFieldType = 'enum' | 'boolean' | 'integer' | 'number';

export interface DecisionField {
  name: string;
  type: DecisionFieldType;
  /** Enum choices; empty/omitted for the other types. */
  choices?: string[];
  description?: string;
}

export interface DecisionLlmSettings {
  baseUrl: string;
  model: string;
  provider: string;
}

export interface RouterDecision {
  instructions: string;
  /** Context template with {{attribute}} placeholders resolved from the row. */
  contextTemplate: string;
  fields: DecisionField[];
  llm: DecisionLlmSettings;
}

export type RouteConditionOp = 'equals' | 'notEquals' | 'contains';

export interface RouteCondition {
  field: string;
  op: RouteConditionOp;
  value: string;
}

export interface RouterRoute {
  name: string;
  flowId: string;
  when: RouteCondition[];
}

export interface RouterConfig {
  entity: RouterEntity;
  decision: RouterDecision;
  routes: RouterRoute[];
  /** Flow run when no route matches; empty/null disables flow execution. */
  defaultFlowId: string;
}

export interface IngestResult {
  ingested: number;
  patched: number;
  keys: string[];
}

export interface DecideRowResult {
  rowKeyId: string;
  key: string;
  decision: Record<string, unknown>;
  /** Matched route name, or "" when the default flow applied. */
  route: string;
  flowId: string;
  /** Flow status string, "skipped" when no flow ran, "error" when the flow failed/missing. */
  flowStatus: string;
  error?: string;
}

export interface DecideResult {
  decided: number;
  errors: number;
  results: DecideRowResult[];
}

export interface TestResult {
  decision: Record<string, unknown>;
  route: string | null;
}

export interface RouterRecord {
  rowKeyId: string;
  capturedAtUtc?: string;
  [key: string]: unknown;
}

export interface RouterRecordsResponse {
  domain: string;
  rows: RouterRecord[];
}

async function fail(res: Response): Promise<never> {
  let message = `Request failed with status ${res.status}`;
  try {
    const body = (await res.json()) as { error?: string };
    if (body && typeof body.error === 'string' && body.error.length > 0) message = body.error;
  } catch { /* non-JSON error body - keep the status message */ }
  throw new Error(message);
}

const JSON_HEADERS = { 'Content-Type': 'application/json' };

export const DecisionRouterService = {
  /** The persisted router config document. */
  async getConfig(): Promise<RouterConfig> {
    const res = await fetch('/api/decision-router/config');
    if (!res.ok) return fail(res);
    return (await res.json()) as RouterConfig;
  },

  /** Save the config document (400 {error} on invalid: empty route name, empty condition field, …). */
  async putConfig(config: RouterConfig): Promise<void> {
    const res = await fetch('/api/decision-router/config', {
      method: 'PUT',
      headers: JSON_HEADERS,
      body: JSON.stringify(config),
    });
    if (!res.ok) return fail(res);
  },

  /** Upsert records into the entity's EAV domain — idempotent on entity.rowKeyAttribute (patch/merge, else append). */
  async ingest(records: Array<Record<string, unknown>>): Promise<IngestResult> {
    const res = await fetch('/api/decision-router/ingest', {
      method: 'POST',
      headers: JSON_HEADERS,
      body: JSON.stringify({ records }),
    });
    if (!res.ok) return fail(res);
    return (await res.json()) as IngestResult;
  },

  /** Decide rows (by keys, else all rows of the domain): LLM decision → route → synchronous flow run. */
  async decide(keys?: string[], execute = true): Promise<DecideResult> {
    const res = await fetch('/api/decision-router/decide', {
      method: 'POST',
      headers: JSON_HEADERS,
      body: JSON.stringify({ keys: keys && keys.length > 0 ? keys : undefined, execute }),
    });
    if (!res.ok) return fail(res);
    return (await res.json()) as DecideResult;
  },

  /** Dry run for one record: decision + matched route name. Never executes flows, never persists. */
  async test(record: Record<string, unknown>): Promise<TestResult> {
    const res = await fetch('/api/decision-router/test', {
      method: 'POST',
      headers: JSON_HEADERS,
      body: JSON.stringify({ record }),
    });
    if (!res.ok) return fail(res);
    return (await res.json()) as TestResult;
  },

  /** All rows of the entity's domain with captured attributes + decisionRoute/decisionStatus. */
  async records(): Promise<RouterRecordsResponse> {
    const res = await fetch('/api/decision-router/records');
    if (!res.ok) return fail(res);
    return (await res.json()) as RouterRecordsResponse;
  },

  /** Flow ids + names for the route/default flow pickers (GET /api/flows — not router-scoped). */
  async listFlows(): Promise<Array<{ id: string; name: string }>> {
    const res = await fetch('/api/flows');
    if (!res.ok) return fail(res);
    const list = (await res.json()) as Array<{ id?: string | number; name?: string }>;
    return list
      .map((f) => ({ id: String(f.id ?? ''), name: f.name || String(f.id ?? '') }))
      .filter((f) => f.id);
  },
};
