import { useCallback, useEffect, useState } from 'react';
import Editor from '@monaco-editor/react';
import { AlertCircle, Braces, GitBranch, Plus, RefreshCw, Save, Trash2, X } from 'lucide-react';
import {
  DecisionRouterService,
  type DecideResult,
  type DecisionField,
  type RouteCondition,
  type RouterConfig,
  type RouterRecordsResponse,
  type RouterRoute,
  type TestResult,
} from '@services/decisionRouterService';
import { showToast } from '@stores/useToastStore';

// ═══════════════════════════════════════════════════════════
// DecisionRouterWindow — full-screen workspace for the Decision Router:
// entity schema + LLM decision contract + first-match-wins routes over
// EAV rows, with ingest/decide/test tooling and a records viewer.
// Chrome mirrors FormBuilderWindow (tabs, design/json toggle, dark theme).
// ═══════════════════════════════════════════════════════════

type Tab = 'router' | 'ingest' | 'records';

const FIELD_TYPES: Array<DecisionField['type']> = ['enum', 'boolean', 'integer', 'number'];
const CONDITION_OPS: Array<RouteCondition['op']> = ['equals', 'notEquals', 'contains'];

const EMPTY_CONFIG: RouterConfig = {
  entity: { name: '', rowKeyAttribute: '', attributes: [] },
  decision: { instructions: '', contextTemplate: '', fields: [], llm: { baseUrl: '', model: '', provider: '' } },
  routes: [],
  defaultFlowId: '',
};

const API_DOCS = `POST /api/decision-router/ingest
  curl -X POST http://localhost:5000/api/decision-router/ingest \\
    -H "Content-Type: application/json" \\
    -d '{"records": [{"ticketId": "T-1", "subject": "Billing issue"}]}'

POST /api/decision-router/decide
  curl -X POST http://localhost:5000/api/decision-router/decide \\
    -H "Content-Type: application/json" \\
    -d '{"keys": ["T-1"], "execute": true}'`;

const inputCls = 'bg-gray-800 border border-gray-700 rounded px-2 py-1.5 text-xs text-gray-200 focus:outline-none focus:border-emerald-500';
const labelCls = 'text-[10px] font-semibold text-gray-500 uppercase tracking-wide';
const addBtnCls = 'flex items-center gap-1 px-2 py-1 rounded bg-gray-800/80 text-gray-300 hover:text-emerald-300 hover:bg-gray-800 border border-gray-700 text-[11px] transition-colors';

function errorMessage(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}

/** Tolerant normalization: the server may omit optional members; the editor needs every field present. */
function normalizeConfig(raw: Partial<RouterConfig> | null | undefined): RouterConfig {
  const c = raw ?? {};
  return {
    entity: {
      name: c.entity?.name ?? '',
      rowKeyAttribute: c.entity?.rowKeyAttribute ?? '',
      attributes: c.entity?.attributes ?? [],
    },
    decision: {
      instructions: c.decision?.instructions ?? '',
      contextTemplate: c.decision?.contextTemplate ?? '',
      fields: (c.decision?.fields ?? []).map((f) => ({
        name: f.name ?? '',
        type: f.type ?? 'enum',
        choices: f.choices ?? [],
        description: f.description ?? '',
      })),
      llm: {
        baseUrl: c.decision?.llm?.baseUrl ?? '',
        model: c.decision?.llm?.model ?? '',
        provider: c.decision?.llm?.provider ?? '',
      },
    },
    routes: (c.routes ?? []).map((r) => ({
      name: r.name ?? '',
      flowId: r.flowId ?? '',
      when: (r.when ?? []).map((w) => ({ field: w.field ?? '', op: w.op ?? 'equals', value: w.value ?? '' })),
    })),
    defaultFlowId: c.defaultFlowId ?? '',
  };
}

/** Badge tone for a flow status: skipped amber, error red, a real flow status emerald. */
function statusBadgeCls(status: string): string {
  if (status === 'skipped') return 'text-amber-300 bg-amber-500/10 border-amber-600/40';
  if (status === 'error') return 'text-red-400 bg-red-500/10 border-red-700/40';
  return 'text-emerald-300 bg-emerald-500/10 border-emerald-700/40';
}

// ── Repeater rows ────────────────────────────────────────────────────────────

function DecisionFieldRow({ field, onChange, onRemove }: { field: DecisionField; onChange: (next: DecisionField) => void; onRemove: () => void }) {
  return (
    <div className="flex items-center gap-2 flex-wrap">
      <input
        className={`${inputCls} w-36`}
        placeholder="field name"
        value={field.name}
        onChange={(e) => onChange({ ...field, name: e.target.value })}
      />
      <select
        className={`${inputCls} w-28`}
        value={field.type}
        onChange={(e) => onChange({ ...field, type: e.target.value as DecisionField['type'] })}
      >
        {FIELD_TYPES.map((t) => <option key={t} value={t}>{t}</option>)}
      </select>
      {field.type === 'enum' && (
        <input
          className={`${inputCls} flex-1 min-w-[10rem]`}
          placeholder="choices, comma-separated"
          value={(field.choices ?? []).join(', ')}
          onChange={(e) => onChange({ ...field, choices: e.target.value.split(',').map((s) => s.trim()).filter((s) => s.length > 0) })}
        />
      )}
      <input
        className={`${inputCls} flex-1 min-w-[10rem]`}
        placeholder="description"
        value={field.description ?? ''}
        onChange={(e) => onChange({ ...field, description: e.target.value })}
      />
      <button onClick={onRemove} title="Remove field" className="p-1.5 rounded text-gray-500 hover:text-red-400 transition-colors shrink-0">
        <Trash2 className="w-3.5 h-3.5" />
      </button>
    </div>
  );
}

function ConditionRow({ cond, onChange, onRemove }: { cond: RouteCondition; onChange: (next: RouteCondition) => void; onRemove: () => void }) {
  return (
    <div className="flex items-center gap-2 flex-wrap">
      <input
        className={`${inputCls} w-36`}
        placeholder="field"
        value={cond.field}
        onChange={(e) => onChange({ ...cond, field: e.target.value })}
      />
      <select
        className={`${inputCls} w-28`}
        value={cond.op}
        onChange={(e) => onChange({ ...cond, op: e.target.value as RouteCondition['op'] })}
      >
        {CONDITION_OPS.map((op) => <option key={op} value={op}>{op}</option>)}
      </select>
      <input
        className={`${inputCls} flex-1 min-w-[10rem]`}
        placeholder="value"
        value={cond.value}
        onChange={(e) => onChange({ ...cond, value: e.target.value })}
      />
      <button onClick={onRemove} title="Remove condition" className="p-1.5 rounded text-gray-500 hover:text-red-400 transition-colors shrink-0">
        <Trash2 className="w-3.5 h-3.5" />
      </button>
    </div>
  );
}

function RouteCard({ route, flows, onChange, onRemove }: { route: RouterRoute; flows: Array<{ id: string; name: string }>; onChange: (next: RouterRoute) => void; onRemove: () => void }) {
  const setCondition = (i: number, next: RouteCondition) => {
    const when = route.when.slice();
    when[i] = next;
    onChange({ ...route, when });
  };
  return (
    <div className="rounded-lg border border-gray-800 bg-gray-900/40 p-3 space-y-2">
      <div className="flex items-center gap-2 flex-wrap">
        <input
          className={`${inputCls} w-44`}
          placeholder="route name"
          value={route.name}
          onChange={(e) => onChange({ ...route, name: e.target.value })}
        />
        <select
          className={`${inputCls} w-60`}
          value={route.flowId}
          onChange={(e) => onChange({ ...route, flowId: e.target.value })}
        >
          <option value="">— no flow —</option>
          {flows.map((f) => <option key={f.id} value={f.id}>{f.name || f.id}</option>)}
        </select>
        <span className="text-[10px] text-gray-500">when ALL match:</span>
        <div className="flex-1" />
        <button onClick={onRemove} title="Remove route" className="p-1.5 rounded text-gray-500 hover:text-red-400 transition-colors shrink-0">
          <Trash2 className="w-3.5 h-3.5" />
        </button>
      </div>
      <div className="space-y-1.5 pl-1">
        {route.when.map((cond, i) => (
          <ConditionRow
            key={i}
            cond={cond}
            onChange={(next) => setCondition(i, next)}
            onRemove={() => onChange({ ...route, when: route.when.filter((_, j) => j !== i) })}
          />
        ))}
        <button
          onClick={() => onChange({ ...route, when: [...route.when, { field: '', op: 'equals', value: '' }] })}
          className={addBtnCls}
        >
          <Plus className="w-3 h-3" /> Add condition
        </button>
      </div>
    </div>
  );
}

// ── Window ───────────────────────────────────────────────────────────────────

export function DecisionRouterWindow({ onClose }: { onClose: () => void }) {
  const [tab, setTab] = useState<Tab>('router');

  // ── Config editor state ───────────────────────────────────────────────────
  const [config, setConfig] = useState<RouterConfig>(EMPTY_CONFIG);
  const [isDirty, setIsDirty] = useState(false);
  const [showJson, setShowJson] = useState(false);
  const [configJson, setConfigJson] = useState('');
  const [jsonError, setJsonError] = useState<string | null>(null);
  const [flows, setFlows] = useState<Array<{ id: string; name: string }>>([]);
  const [busy, setBusy] = useState(false);

  // ── Ingest tab state ──────────────────────────────────────────────────────
  const [recordsText, setRecordsText] = useState('');
  const [ingestBusy, setIngestBusy] = useState(false);
  const [ingestSummary, setIngestSummary] = useState<string | null>(null);
  const [decideResult, setDecideResult] = useState<DecideResult | null>(null);
  const [testResult, setTestResult] = useState<TestResult | null>(null);

  // ── Records tab state ─────────────────────────────────────────────────────
  const [recordsData, setRecordsData] = useState<RouterRecordsResponse | null>(null);
  const [recordsBusy, setRecordsBusy] = useState(false);

  /** Apply a config edit (design mode) and mark the draft dirty. */
  const patch = useCallback((fn: (c: RouterConfig) => RouterConfig) => {
    setConfig((c) => fn(c));
    setIsDirty(true);
  }, []);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const cfg = await DecisionRouterService.getConfig();
        if (!cancelled) setConfig(normalizeConfig(cfg));
      } catch (err) {
        if (!cancelled) showToast({ type: 'error', message: `Failed to load router config: ${errorMessage(err)}` });
      }
      try {
        const f = await DecisionRouterService.listFlows();
        if (!cancelled) setFlows(f);
      } catch { /* flow pickers degrade to empty lists */ }
    })();
    return () => { cancelled = true; };
  }, []);

  // ── Config save ───────────────────────────────────────────────────────────

  const handleSave = useCallback(async () => {
    let body = config;
    if (showJson) {
      try {
        body = normalizeConfig(JSON.parse(configJson) as Partial<RouterConfig>);
        setJsonError(null);
      } catch (err) {
        setJsonError(errorMessage(err));
        showToast({ type: 'error', message: `Config JSON invalid: ${errorMessage(err)}` });
        return;
      }
    }
    if (!body.entity.name.trim()) {
      showToast({ type: 'error', message: 'entity.name is required' });
      return;
    }
    setBusy(true);
    try {
      await DecisionRouterService.putConfig(body);
      setConfig(body);
      setIsDirty(false);
      showToast({ type: 'success', message: `Router config for "${body.entity.name}" saved` });
    } catch (err) {
      showToast({ type: 'error', message: errorMessage(err) });
    } finally {
      setBusy(false);
    }
  }, [config, showJson, configJson]);

  // ── Design/json toggle ────────────────────────────────────────────────────

  const enterJsonMode = useCallback(() => {
    setConfigJson(JSON.stringify(config, null, 2));
    setJsonError(null);
    setShowJson(true);
  }, [config]);

  const exitJsonMode = useCallback(() => {
    try {
      setConfig(normalizeConfig(JSON.parse(configJson) as Partial<RouterConfig>));
      setJsonError(null);
      setShowJson(false);
    } catch (err) {
      setJsonError(errorMessage(err));
      showToast({ type: 'error', message: `Config JSON invalid: ${errorMessage(err)}` });
    }
  }, [configJson]);

  // ── Config edit helpers (design mode) ─────────────────────────────────────

  const setField = (i: number, next: DecisionField) =>
    patch((c) => {
      const fields = c.decision.fields.slice();
      fields[i] = next;
      return { ...c, decision: { ...c.decision, fields } };
    });

  const setRoute = (i: number, next: RouterRoute) =>
    patch((c) => {
      const routes = c.routes.slice();
      routes[i] = next;
      return { ...c, routes };
    });

  // ── Ingest tab actions ────────────────────────────────────────────────────

  /** Parse the textarea as a records array (object → single record, array → records). */
  const parseRecordsInput = useCallback((): Array<Record<string, unknown>> | null => {
    const text = recordsText.trim();
    if (!text) {
      showToast({ type: 'error', message: 'Paste a JSON record object or array of records first' });
      return null;
    }
    try {
      const parsed: unknown = JSON.parse(text);
      if (Array.isArray(parsed)) return parsed as Array<Record<string, unknown>>;
      if (parsed && typeof parsed === 'object') return [parsed as Record<string, unknown>];
      showToast({ type: 'error', message: 'Expected a JSON object or array of objects' });
    } catch (err) {
      showToast({ type: 'error', message: `Records JSON invalid: ${errorMessage(err)}` });
    }
    return null;
  }, [recordsText]);

  const handleIngest = useCallback(async () => {
    const records = parseRecordsInput();
    if (!records) return;
    setIngestBusy(true);
    try {
      const res = await DecisionRouterService.ingest(records);
      setIngestSummary(`Ingested ${res.ingested} · patched ${res.patched} · keys: ${res.keys.length > 0 ? res.keys.join(', ') : '—'}`);
      showToast({ type: 'success', message: `Ingest complete — ${res.ingested} ingested, ${res.patched} patched` });
    } catch (err) {
      showToast({ type: 'error', message: errorMessage(err) });
    } finally {
      setIngestBusy(false);
    }
  }, [parseRecordsInput]);

  const handleDecide = useCallback(async () => {
    setIngestBusy(true);
    try {
      const res = await DecisionRouterService.decide(undefined, true);
      setDecideResult(res);
      showToast({ type: res.errors > 0 ? 'error' : 'success', message: `Decided ${res.decided} row(s)${res.errors > 0 ? ` — ${res.errors} error(s)` : ''}` });
    } catch (err) {
      showToast({ type: 'error', message: errorMessage(err) });
    } finally {
      setIngestBusy(false);
    }
  }, []);

  const handleTest = useCallback(async () => {
    const records = parseRecordsInput();
    if (!records) return;
    setIngestBusy(true);
    try {
      const res = await DecisionRouterService.test(records[0]);
      setTestResult(res);
      showToast({ type: 'success', message: `Test route: ${res.route || '—'}` });
    } catch (err) {
      showToast({ type: 'error', message: errorMessage(err) });
    } finally {
      setIngestBusy(false);
    }
  }, [parseRecordsInput]);

  // ── Records tab ───────────────────────────────────────────────────────────

  const loadRecords = useCallback(async () => {
    setRecordsBusy(true);
    try {
      setRecordsData(await DecisionRouterService.records());
    } catch (err) {
      showToast({ type: 'error', message: errorMessage(err) });
    } finally {
      setRecordsBusy(false);
    }
  }, []);

  useEffect(() => {
    if (tab === 'records') void loadRecords();
  }, [tab, loadRecords]);

  const rowKeyAttr = config.entity.rowKeyAttribute;

  return (
    <div className="fixed inset-0 z-50 flex flex-col bg-gray-950 text-gray-200">
      {/* Header bar */}
      <div className="flex items-center justify-between px-4 py-2.5 border-b border-gray-800 bg-gray-900 shrink-0">
        <div className="flex items-center gap-2 min-w-0">
          <GitBranch className="w-4 h-4 text-emerald-400 shrink-0" />
          <h2 className="text-sm font-semibold truncate">Decision Router</h2>
          {config.entity.name && (
            <span className="text-[10px] px-1.5 py-0.5 rounded bg-gray-800 text-gray-400 border border-gray-700 shrink-0 font-mono" title="Configured entity (EAV domain)">
              {config.entity.name}
            </span>
          )}
        </div>
        <div className="flex items-center gap-1 shrink-0">
          {(['router', 'ingest', 'records'] as Tab[]).map((t) => (
            <button
              key={t}
              onClick={() => setTab(t)}
              className={`px-3 py-1.5 rounded-md text-xs font-medium capitalize transition-colors ${tab === t ? 'bg-emerald-600/20 text-emerald-300 border border-emerald-700/50' : 'text-gray-400 hover:text-gray-200 border border-transparent'}`}
            >
              {t}
            </button>
          ))}
          <div className="h-5 w-px bg-gray-700 mx-1" />
          <button
            onClick={onClose}
            title="Close"
            className="p-1.5 rounded-md text-gray-400 hover:text-white bg-gray-800/60 hover:bg-gray-700 border border-gray-700 transition-colors"
          >
            <X className="w-4 h-4" />
          </button>
        </div>
      </div>

      {/* ── Router tab: config editor ─────────────────────────────────────── */}
      {tab === 'router' && (
        <div className="flex-1 min-h-0 flex flex-col">
          <div className="flex items-center gap-2 px-4 py-2 border-b border-gray-800 shrink-0">
            {(['design', 'json'] as const).map((m) => (
              <button
                key={m}
                onClick={() => (m === 'json' ? !showJson && enterJsonMode() : showJson && exitJsonMode())}
                title={m === 'json' ? 'Edit the raw config document' : 'Compose with the form editor'}
                className={`flex items-center gap-1 px-2.5 py-1 rounded-md text-[11px] font-medium capitalize transition-colors ${
                  showJson === (m === 'json')
                    ? 'bg-emerald-600/20 text-emerald-300 border border-emerald-700/50'
                    : 'text-gray-400 hover:text-gray-200 border border-transparent'
                }`}
              >
                {m === 'json' && <Braces className="w-3 h-3" />}
                {m}
              </button>
            ))}
            {isDirty && <span className="text-[10px] text-amber-400">unsaved changes</span>}
            <div className="flex-1" />
            <button
              onClick={() => void handleSave()}
              disabled={busy}
              className="flex items-center gap-1.5 px-3 py-1.5 rounded-md text-xs font-medium bg-emerald-600 hover:bg-emerald-500 text-white disabled:opacity-50 transition-colors"
            >
              <Save className="w-3.5 h-3.5" /> Save
            </button>
          </div>

          {showJson ? (
            <div className="flex-1 min-h-0 flex flex-col">
              <div className="flex-1 min-h-0">
                <Editor
                  height="100%"
                  defaultLanguage="json"
                  theme="vs-dark"
                  value={configJson}
                  onChange={(v) => {
                    const next = v ?? '';
                    setConfigJson(next);
                    setIsDirty(true);
                    try {
                      JSON.parse(next);
                      setJsonError(null);
                    } catch (err) {
                      setJsonError(errorMessage(err));
                    }
                  }}
                  options={{ minimap: { enabled: false }, fontSize: 12, scrollBeyondLastLine: false }}
                />
              </div>
              {jsonError && (
                <div className="shrink-0 flex items-start gap-2 px-4 py-2 border-t border-red-900 bg-red-950/40 text-[11px] text-red-300">
                  <AlertCircle className="w-3.5 h-3.5 shrink-0 mt-0.5" />
                  <span>Invalid JSON — save is blocked: {jsonError}</span>
                </div>
              )}
            </div>
          ) : (
            <div className="flex-1 overflow-y-auto p-4 space-y-5">
              {/* Entity */}
              <section>
                <p className={labelCls}>Entity</p>
                <div className="mt-2 grid grid-cols-2 gap-2 max-w-2xl">
                  <input
                    className={inputCls}
                    placeholder="Entity name (e.g. support_ticket)"
                    value={config.entity.name}
                    onChange={(e) => patch((c) => ({ ...c, entity: { ...c.entity, name: e.target.value } }))}
                  />
                  <input
                    className={inputCls}
                    placeholder="Row key attribute (e.g. ticketId)"
                    value={config.entity.rowKeyAttribute}
                    onChange={(e) => patch((c) => ({ ...c, entity: { ...c.entity, rowKeyAttribute: e.target.value } }))}
                  />
                </div>
              </section>

              {/* Decision */}
              <section>
                <p className={labelCls}>Decision</p>
                <div className="mt-2 space-y-2 max-w-3xl">
                  <textarea
                    rows={2}
                    className={`${inputCls} w-full resize-y`}
                    placeholder="Instructions (e.g. Classify this support ticket.)"
                    value={config.decision.instructions}
                    onChange={(e) => patch((c) => ({ ...c, decision: { ...c.decision, instructions: e.target.value } }))}
                  />
                  <textarea
                    rows={3}
                    className={`${inputCls} w-full resize-y font-mono`}
                    placeholder={'Context template — {{attribute}} placeholders resolved from the row, e.g.\nSubject: {{subject}}\nTier: {{tier}}'}
                    value={config.decision.contextTemplate}
                    onChange={(e) => patch((c) => ({ ...c, decision: { ...c.decision, contextTemplate: e.target.value } }))}
                  />
                  <div className="space-y-1.5">
                    {config.decision.fields.map((f, i) => (
                      <DecisionFieldRow key={i} field={f} onChange={(next) => setField(i, next)} onRemove={() => patch((c) => ({ ...c, decision: { ...c.decision, fields: c.decision.fields.filter((_, j) => j !== i) } }))} />
                    ))}
                    <button
                      onClick={() => patch((c) => ({ ...c, decision: { ...c.decision, fields: [...c.decision.fields, { name: '', type: 'enum', choices: [], description: '' }] } }))}
                      className={addBtnCls}
                    >
                      <Plus className="w-3 h-3" /> Add field
                    </button>
                  </div>
                </div>
              </section>

              {/* LLM */}
              <section>
                <p className={labelCls}>LLM <span className="normal-case font-normal">(used only when decision fields exist and a base URL is set)</span></p>
                <div className="mt-2 grid grid-cols-3 gap-2 max-w-3xl">
                  <input
                    className={inputCls}
                    placeholder="Base URL (e.g. http://localhost:5000)"
                    value={config.decision.llm.baseUrl}
                    onChange={(e) => patch((c) => ({ ...c, decision: { ...c.decision, llm: { ...c.decision.llm, baseUrl: e.target.value } } }))}
                  />
                  <input
                    className={inputCls}
                    placeholder="Model (optional)"
                    value={config.decision.llm.model}
                    onChange={(e) => patch((c) => ({ ...c, decision: { ...c.decision, llm: { ...c.decision.llm, model: e.target.value } } }))}
                  />
                  <input
                    className={inputCls}
                    placeholder="Provider (optional)"
                    value={config.decision.llm.provider}
                    onChange={(e) => patch((c) => ({ ...c, decision: { ...c.decision, llm: { ...c.decision.llm, provider: e.target.value } } }))}
                  />
                </div>
              </section>

              {/* Routes */}
              <section>
                <p className={labelCls}>Routes <span className="normal-case font-normal">(evaluated in order, first match wins)</span></p>
                <div className="mt-2 space-y-2 max-w-3xl">
                  {config.routes.length === 0 && <p className="text-xs text-gray-500 italic">No routes — every row falls through to the default flow.</p>}
                  {config.routes.map((r, i) => (
                    <RouteCard
                      key={i}
                      route={r}
                      flows={flows}
                      onChange={(next) => setRoute(i, next)}
                      onRemove={() => patch((c) => ({ ...c, routes: c.routes.filter((_, j) => j !== i) }))}
                    />
                  ))}
                  <button
                    onClick={() => patch((c) => ({ ...c, routes: [...c.routes, { name: '', flowId: '', when: [] }] }))}
                    className={addBtnCls}
                  >
                    <Plus className="w-3 h-3" /> Add route
                  </button>
                </div>
              </section>

              {/* Default flow */}
              <section>
                <p className={labelCls}>Default flow <span className="normal-case font-normal">(when no route matches; empty disables flow execution)</span></p>
                <select
                  className={`${inputCls} w-72 mt-2 block`}
                  value={config.defaultFlowId}
                  onChange={(e) => patch((c) => ({ ...c, defaultFlowId: e.target.value }))}
                >
                  <option value="">— no flow —</option>
                  {flows.map((f) => <option key={f.id} value={f.id}>{f.name || f.id}</option>)}
                </select>
              </section>
            </div>
          )}
        </div>
      )}

      {/* ── Ingest tab: docs + ingest/decide/test tooling ─────────────────── */}
      {tab === 'ingest' && (
        <div className="flex-1 min-h-0 overflow-y-auto p-4 space-y-4">
          <div className="rounded-lg border border-gray-800 bg-gray-900/60 p-3">
            <p className={labelCls}>Endpoints</p>
            <pre className="mt-2 text-[11px] font-mono text-gray-400 whitespace-pre-wrap leading-relaxed">{API_DOCS}</pre>
          </div>

          <div>
            <p className={labelCls}>Records JSON — object or array of records</p>
            <textarea
              rows={8}
              className={`${inputCls} w-full mt-2 resize-y font-mono`}
              placeholder='{"ticketId": "T-1", "subject": "Billing issue"}  — or —  [{"ticketId": "T-1", …}, {"ticketId": "T-2", …}]'
              value={recordsText}
              onChange={(e) => setRecordsText(e.target.value)}
            />
          </div>

          <div className="flex items-center gap-2 flex-wrap">
            <button
              onClick={() => void handleIngest()}
              disabled={ingestBusy}
              className="px-3 py-1.5 rounded-md text-xs font-medium bg-emerald-600 hover:bg-emerald-500 text-white disabled:opacity-50 transition-colors"
            >
              Ingest
            </button>
            <button
              onClick={() => void handleDecide()}
              disabled={ingestBusy}
              className="px-3 py-1.5 rounded-md text-xs font-medium bg-indigo-600 hover:bg-indigo-500 text-white disabled:opacity-50 transition-colors"
            >
              Decide
            </button>
            <button
              onClick={() => void handleTest()}
              disabled={ingestBusy}
              className="px-3 py-1.5 rounded-md text-xs font-medium bg-gray-700 hover:bg-gray-600 text-gray-200 disabled:opacity-50 transition-colors"
              title="Dry run: decision + matched route for the first record — no flow execution, nothing persisted"
            >
              Test record
            </button>
            {ingestBusy && <span className="text-[11px] text-gray-500">working…</span>}
          </div>

          {ingestSummary && (
            <div className="rounded-lg border border-emerald-800/50 bg-emerald-950/30 px-3 py-2 text-[11px] text-emerald-200">
              {ingestSummary}
            </div>
          )}

          {testResult && (
            <div className="rounded-lg border border-gray-800 bg-gray-900/60 px-3 py-2 text-xs">
              <span className="text-gray-500">Test (dry run): </span>
              <span className="text-gray-300">route </span>
              <span className="font-mono text-emerald-300">{testResult.route || '—'}</span>
              <span className="text-gray-300"> · decision </span>
              <span className="font-mono text-gray-400">{JSON.stringify(testResult.decision)}</span>
            </div>
          )}

          {decideResult && (
            <div className="rounded-lg border border-gray-800 overflow-hidden">
              <div className="px-3 py-2 bg-gray-900 text-[10px] uppercase tracking-wide text-gray-500">
                Decide results — {decideResult.decided} decided, {decideResult.errors} error(s)
              </div>
              <table className="w-full text-left text-xs">
                <thead className="bg-gray-900/60 text-[10px] uppercase tracking-wide text-gray-500">
                  <tr>
                    <th className="px-3 py-2 font-medium">Key</th>
                    <th className="px-3 py-2 font-medium">Decision</th>
                    <th className="px-3 py-2 font-medium">Route</th>
                    <th className="px-3 py-2 font-medium">Flow status</th>
                    <th className="px-3 py-2 font-medium">Error</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-gray-800">
                  {decideResult.results.map((r) => (
                    <tr key={r.rowKeyId} className="align-top">
                      <td className="px-3 py-2 font-mono text-[11px] text-gray-300">{r.key || r.rowKeyId}</td>
                      <td className="px-3 py-2 font-mono text-[11px] text-gray-400 max-w-[18rem] truncate" title={JSON.stringify(r.decision)}>
                        {JSON.stringify(r.decision)}
                      </td>
                      <td className="px-3 py-2 text-gray-300">{r.route || '—'}</td>
                      <td className="px-3 py-2">
                        <span className={`inline-block px-1.5 py-0.5 rounded border text-[10px] ${statusBadgeCls(r.flowStatus)}`}>
                          {r.flowStatus || '—'}
                        </span>
                      </td>
                      <td className="px-3 py-2 text-[11px] text-red-400">{r.error ?? ''}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}

      {/* ── Records tab: EAV rows with decision outcomes ──────────────────── */}
      {tab === 'records' && (
        <div className="flex-1 min-h-0 flex flex-col">
          <div className="flex items-center gap-3 px-4 py-2 border-b border-gray-800 shrink-0">
            <span className="text-[11px] text-gray-400">
              Domain: <span className="font-mono text-gray-200">{recordsData?.domain || config.entity.name || '—'}</span>
            </span>
            {recordsData && <span className="text-[11px] text-gray-500">{recordsData.rows.length} row(s)</span>}
            <div className="flex-1" />
            <button
              onClick={() => void loadRecords()}
              disabled={recordsBusy}
              className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-md text-xs font-medium text-gray-300 hover:text-white bg-gray-800/60 hover:bg-gray-700 border border-gray-700 disabled:opacity-50 transition-colors"
            >
              <RefreshCw className="w-3.5 h-3.5" /> Refresh
            </button>
          </div>
          <div className="flex-1 overflow-auto">
            {!recordsData ? (
              <p className="p-4 text-xs text-gray-500 italic">{recordsBusy ? 'Loading…' : 'No records loaded.'}</p>
            ) : recordsData.rows.length === 0 ? (
              <p className="p-4 text-xs text-gray-500 italic">No rows in this domain yet — ingest some records first.</p>
            ) : (
              <table className="w-full text-left text-xs">
                <thead className="bg-gray-900 text-[10px] uppercase tracking-wide text-gray-500 sticky top-0">
                  <tr>
                    <th className="px-3 py-2 font-medium">Row Key Id</th>
                    <th className="px-3 py-2 font-medium">{rowKeyAttr || 'key'}</th>
                    <th className="px-3 py-2 font-medium">Decision Route</th>
                    <th className="px-3 py-2 font-medium">Decision Status</th>
                    <th className="px-3 py-2 font-medium">Captured (UTC)</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-gray-800">
                  {recordsData.rows.map((row) => {
                    const status = typeof row.decisionStatus === 'string' ? row.decisionStatus : '';
                    const route = typeof row.decisionRoute === 'string' ? row.decisionRoute : '';
                    return (
                      <tr key={row.rowKeyId} className="align-top">
                        <td className="px-3 py-2 font-mono text-[11px] text-gray-400">{row.rowKeyId}</td>
                        <td className="px-3 py-2 text-gray-300">{rowKeyAttr ? String(row[rowKeyAttr] ?? '—') : '—'}</td>
                        <td className="px-3 py-2 text-gray-300">{route || '—'}</td>
                        <td className="px-3 py-2">
                          {status ? (
                            <span className={`inline-block px-1.5 py-0.5 rounded border text-[10px] ${statusBadgeCls(status)}`}>{status}</span>
                          ) : (
                            <span className="text-gray-600">—</span>
                          )}
                        </td>
                        <td className="px-3 py-2 font-mono text-[10px] text-gray-500">{row.capturedAtUtc ?? '—'}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            )}
          </div>
        </div>
      )}
    </div>
  );
}
