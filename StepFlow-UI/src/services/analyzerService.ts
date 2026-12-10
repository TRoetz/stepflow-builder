// ═══════════════════════════════════════════════════════════
// Analyzer Service — browser client for the backend scope-analysis agent.
// One session = one background AI run over a scope directory: the agent
// explores files (and sql:// databases) with read-only + flow tools and
// delivers two Markdown artifacts — an analysis report and a StepFlow
// buildout plan. Sessions keep running server-side; poll get() for progress.
// ═══════════════════════════════════════════════════════════

export interface AnalyzerToolLogEntry {
  iteration: number;
  tool: string;
  arguments: string;
  result: string;
}

export interface AnalyzerCreatedFlow {
  name: string;
  id: string;
}

/** Summary row from GET /api/analyzer/sessions. */
export interface AnalyzerSessionSummary {
  id: string;
  scope: string;
  /** 'running' | 'completed' | 'failed' */
  status: string;
  iterations: number;
  createdAt: string;
  updatedAt: string;
}

/** Full record from GET /api/analyzer/sessions/{id}. */
export interface AnalyzerSession extends AnalyzerSessionSummary {
  instruction?: string;
  baseUrl?: string;
  model?: string;
  toolLog: AnalyzerToolLogEntry[];
  finalAnswer?: string;
  analysisMarkdown?: string;
  buildoutPlanMarkdown?: string;
  flowsCreated: AnalyzerCreatedFlow[];
  error?: string;
}

/** Result of staging browser-uploaded scope files (POST /api/analyzer/uploads). */
export interface AnalyzerStagedUpload {
  uploadId: string;
  /** Server-side directory holding the uploaded files - pass as the session scope. */
  root: string;
  files: { path: string; sizeBytes: number }[];
}

/** The backend wraps errors as { error: { message } } (AiProxy convention). */
async function fail(res: Response): Promise<never> {
  let message = `Request failed with status ${res.status}`;
  try {
    const body = (await res.json()) as { error?: { message?: string } | string };
    if (body && typeof body.error === 'object' && body.error?.message) message = body.error.message;
    else if (body && typeof body.error === 'string' && body.error.length > 0) message = body.error;
  } catch { /* non-JSON error body - keep the status message */ }
  throw new Error(message);
}

export const AnalyzerService = {
  /** Start a background analysis run. Endpoint/model default to the backend Ai config. */
  async start(scope: string, instruction?: string, baseUrl?: string, model?: string): Promise<{ id: string; status: string }> {
    const res = await fetch('/api/analyzer/sessions', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ scope, instruction: instruction || null, baseUrl: baseUrl || null, model: model || null }),
    });
    if (!res.ok) return fail(res);
    return (await res.json()) as { id: string; status: string };
  },

  /** All sessions, newest first. */
  async list(): Promise<AnalyzerSessionSummary[]> {
    const res = await fetch('/api/analyzer/sessions');
    if (!res.ok) return fail(res);
    const body = (await res.json()) as { sessions?: AnalyzerSessionSummary[] };
    return body.sessions ?? [];
  },

  /** One full session record. */
  async get(id: string): Promise<AnalyzerSession> {
    const res = await fetch(`/api/analyzer/sessions/${encodeURIComponent(id)}`);
    if (!res.ok) return fail(res);
    return (await res.json()) as AnalyzerSession;
  },

  /** Delete a session; throws with the backend message on 404. */
  async remove(id: string): Promise<void> {
    const res = await fetch(`/api/analyzer/sessions/${encodeURIComponent(id)}`, { method: 'DELETE' });
    if (!res.ok) return fail(res);
  },

  /** Upload scope files from the browser; the staged root becomes the session scope. */
  async upload(files: File[]): Promise<AnalyzerStagedUpload> {
    const body = new FormData();
    for (const file of files) body.append('files', file, file.webkitRelativePath || file.name);
    const res = await fetch('/api/analyzer/uploads', { method: 'POST', body });
    if (!res.ok) return fail(res);
    return (await res.json()) as AnalyzerStagedUpload;
  },
};