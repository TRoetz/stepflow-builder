import { useCallback, useEffect, useState, type PointerEvent as ReactPointerEvent } from 'react';
import {
  Telescope,
  Play,
  Trash2,
  X,
  RefreshCw,
  ArrowLeft,
  Loader2,
  CheckCircle2,
  AlertCircle,
  Clock,
  FileText,
  GitBranch,
  ChevronRight,
  ChevronDown,
  Upload,
} from 'lucide-react';
import {
  AnalyzerService,
  type AnalyzerSession,
  type AnalyzerSessionSummary,
} from '@services/analyzerService';
import { showToast } from '@stores/useToastStore';

// ═══════════════════════════════════════════════════════════
// ANALYZER PANEL
// Side-window for the server-side scope-analysis agent (backend:
// Analyzer/AnalyzerAgentService.cs). Start a run against a directory,
// watch the tool log live, then read the analysis report and buildout
// plan it produces. Sessions are persisted server-side and survive reloads.
// ═══════════════════════════════════════════════════════════

function errorMessage(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}

function shortTime(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}

function StatusBadge({ status }: { status: string }) {
  if (status === 'completed') {
    return (
      <span className="inline-flex items-center gap-1 text-xs text-emerald-400">
        <CheckCircle2 className="w-3.5 h-3.5" /> completed
      </span>
    );
  }
  if (status === 'failed') {
    return (
      <span className="inline-flex items-center gap-1 text-xs text-red-400">
        <AlertCircle className="w-3.5 h-3.5" /> failed
      </span>
    );
  }
  return (
    <span className="inline-flex items-center gap-1 text-xs text-amber-400">
      <Loader2 className="w-3.5 h-3.5 animate-spin" /> running
    </span>
  );
}

export function AnalyzerPanel({ onClose }: { onClose: () => void }) {
  const [sessions, setSessions] = useState<AnalyzerSessionSummary[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [session, setSession] = useState<AnalyzerSession | null>(null);
  const [error, setError] = useState<string | null>(null);

  // New-analysis form
  const [showForm, setShowForm] = useState(false);
  const [scope, setScope] = useState('');
  const [instruction, setInstruction] = useState('');
  const [starting, setStarting] = useState(false);

  // Tool-log rows expanded by iteration (detail view)
  const [expanded, setExpanded] = useState<Record<number, boolean>>({});

  // Panel width: draggable from the left edge, persisted across reloads.
  const [width, setWidth] = useState(() => {
    const saved = Number(localStorage.getItem('analyzer-panel-width'));
    return saved >= 320 && saved <= 1400 ? saved : 420;
  });
  useEffect(() => {
    localStorage.setItem('analyzer-panel-width', String(width));
  }, [width]);

  const startResize = (e: ReactPointerEvent) => {
    e.preventDefault();
    const startX = e.clientX;
    const startWidth = width;
    const max = Math.min(1400, window.innerWidth - 240);
    const move = (ev: PointerEvent) => setWidth(Math.min(Math.max(startWidth + startX - ev.clientX, 320), max));
    const up = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', up);
      document.body.style.cursor = '';
      document.body.style.userSelect = '';
    };
    document.body.style.cursor = 'col-resize';
    document.body.style.userSelect = 'none';
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
  };

  // Files picked in the browser; uploaded and staged server-side when the session starts.
  const [staged, setStaged] = useState<{ file: File; label: string }[]>([]);

  const addStagedFiles = useCallback((list: FileList | null) => {
    if (!list) return;
    setStaged((prev) => {
      const next = [...prev];
      for (const file of Array.from(list)) {
        const label = file.webkitRelativePath || file.name;
        if (!next.some((s) => s.label === label && s.file.size === file.size)) next.push({ file, label });
      }
      return next;
    });
  }, []);

  const refresh = useCallback(async (): Promise<AnalyzerSessionSummary[]> => {
    try {
      const list = await AnalyzerService.list();
      setSessions(list);
      setError(null);
      return list;
    } catch (err) {
      setError(errorMessage(err));
      return [];
    }
  }, []);

  const loadDetail = useCallback(async (id: string) => {
    try {
      setSession(await AnalyzerService.get(id));
      setError(null);
    } catch (err) {
      setSession(null);
      setError(errorMessage(err));
    }
  }, []);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  useEffect(() => {
    if (selectedId) void loadDetail(selectedId);
  }, [selectedId, loadDetail]);

  // While anything is running, keep list + open detail fresh (agent iterations, tool log).
  const anyRunning = sessions.some((s) => s.status === 'running');
  useEffect(() => {
    if (!anyRunning) return;
    const timer = setInterval(() => {
      void refresh();
      if (selectedId) void loadDetail(selectedId);
    }, 2000);
    return () => clearInterval(timer);
  }, [anyRunning, selectedId, refresh, loadDetail]);

  const handleStart = useCallback(async () => {
    const trimmed = scope.trim();
    if (!trimmed && staged.length === 0) return;
    setStarting(true);
    setError(null);
    try {
      let target = trimmed;
      if (staged.length > 0) {
        // Browser-uploaded scope: stage the files server-side, then analyze the staged copy.
        target = (await AnalyzerService.upload(staged.map((s) => s.file))).root;
      }
      const { id } = await AnalyzerService.start(target, instruction.trim() || undefined);
      setShowForm(false);
      setInstruction('');
      setStaged([]);
      setSelectedId(id);
      await refresh();
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setStarting(false);
    }
  }, [scope, staged, instruction, refresh]);

  const handleDelete = useCallback(
    async (id: string) => {
      try {
        await AnalyzerService.remove(id);
        if (selectedId === id) {
          setSelectedId(null);
          setSession(null);
        }
        await refresh();
      } catch (err) {
        showToast({ type: 'error', message: `Delete failed: ${errorMessage(err)}` });
      }
    },
    [selectedId, refresh]
  );

  return (
    <div
      className="relative shrink-0 bg-gray-900 border-l border-gray-800 flex flex-col h-full"
      style={{ width }}
    >
      {/* Left-edge drag handle: widen the panel to claim more screen real estate */}
      <div
        role="separator"
        aria-orientation="vertical"
        title="Drag to resize"
        onPointerDown={startResize}
        className="absolute left-0 top-0 bottom-0 z-10 w-1.5 -translate-x-1/2 cursor-col-resize hover:bg-indigo-500/40 active:bg-indigo-500/60"
      />
      {/* Header */}
      <div className="flex items-center justify-between px-4 py-3 border-b border-gray-800">
        <div className="flex items-center gap-2">
          <Telescope className="w-4 h-4 text-indigo-400" />
          <span className="text-sm font-semibold text-gray-200">Scope Analyzer</span>
        </div>
        <div className="flex items-center gap-1">
          <button
            onClick={() => void refresh()}
            title="Refresh"
            className="p-1 rounded-md hover:bg-gray-800 text-gray-400 hover:text-gray-200 transition-colors"
          >
            <RefreshCw className="w-4 h-4" />
          </button>
          <button
            onClick={onClose}
            title="Close"
            className="p-1 rounded-md hover:bg-gray-800 text-gray-400 hover:text-gray-200 transition-colors"
          >
            <X className="w-4 h-4" />
          </button>
        </div>
      </div>

      {error && (
        <div className="px-4 py-2 border-b border-gray-800 bg-red-950/40 text-xs text-red-300">
          {error}
        </div>
      )}

      {session ? (
        <SessionDetail
          session={session}
          expanded={expanded}
          onToggleIteration={(i) => setExpanded((e) => ({ ...e, [i]: !e[i] }))}
          onBack={() => {
            setSelectedId(null);
            setSession(null);
          }}
          onDelete={() => void handleDelete(session.id)}
        />
      ) : (
        <>
          {/* New analysis */}
          <div className="px-4 py-3 border-b border-gray-800">
            {showForm ? (
              <div className="space-y-2">
                <input
                  type="text"
                  value={scope}
                  onChange={(e) => setScope(e.target.value)}
                  placeholder="Scope directory (absolute path) — or upload files/folder below…"
                  className="w-full bg-gray-800/50 border border-gray-700/50 rounded-lg px-3 py-2 text-sm text-gray-200 placeholder-gray-500 focus:outline-none focus:border-indigo-500/50 transition-colors"
                />
                <div className="flex gap-2">
                  <label className="flex-1 inline-flex items-center justify-center gap-2 px-3 py-2 rounded-lg border border-gray-700/50 bg-gray-800/50 hover:bg-gray-800 text-xs text-gray-300 cursor-pointer transition-colors">
                    <Upload className="w-3.5 h-3.5" /> Files
                    <input
                      type="file"
                      multiple
                      className="hidden"
                      onChange={(e) => { addStagedFiles(e.target.files); e.target.value = ''; }}
                    />
                  </label>
                  <label className="flex-1 inline-flex items-center justify-center gap-2 px-3 py-2 rounded-lg border border-gray-700/50 bg-gray-800/50 hover:bg-gray-800 text-xs text-gray-300 cursor-pointer transition-colors">
                    <Upload className="w-3.5 h-3.5" /> Folder
                    <input
                      type="file"
                      multiple
                      className="hidden"
                      {...({ webkitdirectory: '', directory: '' } as unknown as React.InputHTMLAttributes<HTMLInputElement>)}
                      onChange={(e) => { addStagedFiles(e.target.files); e.target.value = ''; }}
                    />
                  </label>
                </div>
                {staged.length > 0 && (
                  <div className="rounded-lg border border-gray-700/50 bg-gray-800/30 px-3 py-2 space-y-1 max-h-32 overflow-y-auto">
                    <div className="text-[11px] text-gray-400">
                      {staged.length} file{staged.length === 1 ? '' : 's'} staged ({formatBytes(staged.reduce((n, s) => n + s.file.size, 0))}) — uploaded on start
                    </div>
                    {staged.map((s, i) => (
                      <div key={`${s.label}-${i}`} className="flex items-center justify-between gap-2 text-xs text-gray-300">
                        <span className="truncate" title={s.label}>{s.label}</span>
                        <button
                          onClick={() => setStaged((prev) => prev.filter((_, j) => j !== i))}
                          title="Remove"
                          className="p-0.5 rounded hover:bg-gray-700 text-gray-500 hover:text-gray-300"
                        >
                          <X className="w-3 h-3" />
                        </button>
                      </div>
                    ))}
                  </div>
                )}
                <textarea
                  value={instruction}
                  onChange={(e) => setInstruction(e.target.value)}
                  placeholder="Optional instruction — e.g. 'also create a flow per component'. Empty = analyze and plan only."
                  rows={3}
                  className="w-full bg-gray-800/50 border border-gray-700/50 rounded-lg px-3 py-2 text-sm text-gray-200 placeholder-gray-500 focus:outline-none focus:border-indigo-500/50 transition-colors resize-none"
                />
                <div className="flex gap-2">
                  <button
                    onClick={() => void handleStart()}
                    disabled={starting || (!scope.trim() && staged.length === 0)}
                    className="flex-1 inline-flex items-center justify-center gap-2 px-3 py-2 rounded-lg bg-indigo-600 hover:bg-indigo-500 disabled:opacity-50 text-sm text-white transition-colors"
                  >
                    {starting ? <Loader2 className="w-4 h-4 animate-spin" /> : <Play className="w-4 h-4" />}
                    Start analysis
                  </button>
                  <button
                    onClick={() => setShowForm(false)}
                    className="px-3 py-2 rounded-lg bg-gray-800 hover:bg-gray-700 text-sm text-gray-300 transition-colors"
                  >
                    Cancel
                  </button>
                </div>
                <p className="text-[11px] text-gray-500">
                  Runs against the AI endpoint configured on the server (Ai:BaseUrl / Ai:Model).
                </p>
              </div>
            ) : (
              <button
                onClick={() => setShowForm(true)}
                className="w-full inline-flex items-center justify-center gap-2 px-3 py-2 rounded-lg bg-indigo-600 hover:bg-indigo-500 text-sm text-white transition-colors"
              >
                <Play className="w-4 h-4" />
                New analysis
              </button>
            )}
          </div>

          {/* Session list */}
          <div className="flex-1 overflow-y-auto">
            {sessions.length === 0 ? (
              <div className="px-4 py-8 text-center text-sm text-gray-500">
                No analysis sessions yet
              </div>
            ) : (
              sessions.map((s) => (
                <button
                  key={s.id}
                  onClick={() => setSelectedId(s.id)}
                  className="w-full text-left px-4 py-3 border-b border-gray-800/60 hover:bg-gray-800/40 transition-colors group"
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-sm text-gray-200 truncate font-medium" title={s.scope}>
                      {s.scope.split(/[\\/]/).filter(Boolean).pop() || s.scope}
                    </span>
                    <StatusBadge status={s.status} />
                  </div>
                  <div className="mt-1 flex items-center justify-between gap-2 text-[11px] text-gray-500">
                    <span className="truncate">{s.id.slice(0, 8)} · {s.iterations} iteration{s.iterations === 1 ? '' : 's'}</span>
                    <span className="inline-flex items-center gap-1 shrink-0">
                      <Clock className="w-3 h-3" /> {shortTime(s.updatedAt)}
                    </span>
                  </div>
                  <div className="mt-1 hidden group-hover:flex justify-end">
                    <span
                      role="button"
                      tabIndex={0}
                      onClick={(e) => {
                        e.stopPropagation();
                        void handleDelete(s.id);
                      }}
                      onKeyDown={(e) => {
                        if (e.key === 'Enter') {
                          e.stopPropagation();
                          void handleDelete(s.id);
                        }
                      }}
                      title="Delete session"
                      className="p-1 rounded-md hover:bg-red-900/40 text-gray-500 hover:text-red-400 transition-colors"
                    >
                      <Trash2 className="w-3.5 h-3.5" />
                    </span>
                  </div>
                </button>
              ))
            )}
          </div>

          <div className="px-4 py-3 border-t border-gray-800 text-xs text-gray-500">
            {sessions.length} session{sessions.length === 1 ? '' : 's'} · {sessions.filter((s) => s.status === 'running').length} running
          </div>
        </>
      )}
    </div>
  );
}

// ── Session detail ─────────────────────────────────────────────────────────

function SessionDetail({
  session,
  expanded,
  onToggleIteration,
  onBack,
  onDelete,
}: {
  session: AnalyzerSession;
  expanded: Record<number, boolean>;
  onToggleIteration: (iteration: number) => void;
  onBack: () => void;
  onDelete: () => void;
}) {
  return (
    <>
      <div className="flex items-center justify-between px-4 py-2 border-b border-gray-800">
        <button
          onClick={onBack}
          className="inline-flex items-center gap-1 text-sm text-gray-400 hover:text-gray-200 transition-colors"
        >
          <ArrowLeft className="w-4 h-4" /> Sessions
        </button>
        <button
          onClick={onDelete}
          title="Delete session"
          className="p-1 rounded-md hover:bg-red-900/40 text-gray-400 hover:text-red-400 transition-colors"
        >
          <Trash2 className="w-4 h-4" />
        </button>
      </div>

      <div className="flex-1 overflow-y-auto">
        {/* Meta */}
        <div className="px-4 py-3 border-b border-gray-800 space-y-1.5 text-xs">
          <div className="flex items-center justify-between">
            <StatusBadge status={session.status} />
            <span className="text-gray-500">{session.iterations} iteration{session.iterations === 1 ? '' : 's'}</span>
          </div>
          <div className="text-gray-400 break-all" title={session.scope}>
            <span className="text-gray-500">Scope: </span>{session.scope}
          </div>
          {session.model && (
            <div className="text-gray-400">
              <span className="text-gray-500">Model: </span>{session.model}
            </div>
          )}
          {session.instruction && (
            <div className="text-gray-400 whitespace-pre-wrap">
              <span className="text-gray-500">Instruction: </span>{session.instruction}
            </div>
          )}
        </div>

        {session.status === 'failed' && session.error && (
          <div className="mx-4 my-3 rounded-lg bg-red-950/40 border border-red-900/50 px-3 py-2 text-xs text-red-300 whitespace-pre-wrap">
            {session.error}
          </div>
        )}

        {/* Tool log */}
        {session.toolLog.length > 0 && (
          <div className="border-b border-gray-800">
            <div className="px-4 py-2 text-[11px] font-semibold uppercase tracking-wide text-gray-500">
              Tool log
            </div>
            {session.toolLog.map((entry, i) => (
              <div key={i} className="border-t border-gray-800/60">
                <button
                  onClick={() => onToggleIteration(entry.iteration)}
                  className="w-full flex items-center gap-2 px-4 py-2 text-left hover:bg-gray-800/40 transition-colors"
                >
                  {expanded[entry.iteration] ? (
                    <ChevronDown className="w-3.5 h-3.5 text-gray-500 shrink-0" />
                  ) : (
                    <ChevronRight className="w-3.5 h-3.5 text-gray-500 shrink-0" />
                  )}
                  <span className="text-xs text-gray-300 font-mono">{entry.tool}</span>
                  <span className="text-[11px] text-gray-500 ml-auto shrink-0">#{entry.iteration}</span>
                </button>
                {expanded[entry.iteration] && (
                  <div className="px-4 pb-2 space-y-1">
                    <div className="text-[11px] text-gray-500 break-all">
                      <span className="text-gray-400">args: </span>{entry.arguments}
                    </div>
                    <pre className="text-[11px] text-gray-400 bg-gray-800/40 rounded-lg px-2 py-1.5 whitespace-pre-wrap break-all max-h-40 overflow-y-auto">
                      {entry.result}
                    </pre>
                  </div>
                )}
              </div>
            ))}
          </div>
        )}

        {/* Artifacts */}
        {session.analysisMarkdown && (
          <ArtifactSection title="Analysis report" icon={<FileText className="w-3.5 h-3.5" />} markdown={session.analysisMarkdown} />
        )}
        {session.buildoutPlanMarkdown && (
          <ArtifactSection title="Buildout plan" icon={<GitBranch className="w-3.5 h-3.5" />} markdown={session.buildoutPlanMarkdown} />
        )}

        {!session.analysisMarkdown && !session.buildoutPlanMarkdown && session.finalAnswer && (
          <ArtifactSection title="Final answer" icon={<FileText className="w-3.5 h-3.5" />} markdown={session.finalAnswer} />
        )}

        {session.flowsCreated.length > 0 && (
          <div className="border-b border-gray-800">
            <div className="px-4 py-2 text-[11px] font-semibold uppercase tracking-wide text-gray-500">
              Flows created
            </div>
            {session.flowsCreated.map((f) => (
              <div key={f.id} className="px-4 py-2 border-t border-gray-800/60 text-xs">
                <div className="text-gray-200">{f.name}</div>
                <div className="text-[11px] text-gray-500 font-mono break-all">{f.id}</div>
              </div>
            ))}
          </div>
        )}

        {session.status === 'running' && (
          <div className="px-4 py-3 text-xs text-gray-500 inline-flex items-center gap-2">
            <Loader2 className="w-3.5 h-3.5 animate-spin" /> Agent is working — this view refreshes automatically.
          </div>
        )}
      </div>
    </>
  );
}


// Split markdown into text and ```mermaid fenced blocks so diagrams render natively.
type MarkdownSegment = { type: 'text' | 'mermaid'; content: string };

function splitMermaid(markdown: string): MarkdownSegment[] {
  const segments: MarkdownSegment[] = [];
  const fence = /```mermaid\r?\n([\s\S]*?)```/g;
  let last = 0;
  let m: RegExpExecArray | null;
  while ((m = fence.exec(markdown)) !== null) {
    if (m.index > last) segments.push({ type: 'text', content: markdown.slice(last, m.index) });
    segments.push({ type: 'mermaid', content: m[1] });
    last = m.index + m[0].length;
  }
  if (last < markdown.length) segments.push({ type: 'text', content: markdown.slice(last) });
  return segments;
}

function MermaidBlock({ code }: { code: string }) {
  const [svg, setSvg] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        // Lazy import is deliberate (bundle-split exception to the static-import rule):
        // mermaid is ~2 MB; a static import would ship it to every visitor even when
        // no artifact ever contains a diagram. Load it only on first diagram render.
        const mermaid = (await import('mermaid')).default;
        mermaid.initialize({ startOnLoad: false, theme: 'dark' });
        const id = `mmd-${Math.random().toString(36).slice(2)}`;
        const rendered = await mermaid.render(id, code);
        if (!cancelled) {
          setSvg(rendered.svg);
          setError(null);
        }
      } catch (e) {
        if (!cancelled) setError(errorMessage(e));
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [code]);

  if (error) {
    return (
      <pre className="text-[11px] text-red-300 bg-red-900/20 border border-red-800/40 rounded-lg px-2 py-1.5 whitespace-pre-wrap break-all">
        {`mermaid render failed: ${error}\n\n${code}`}
      </pre>
    );
  }
  if (!svg) {
    return (
      <div className="text-[11px] text-gray-500 inline-flex items-center gap-2 py-2">
        <Loader2 className="w-3.5 h-3.5 animate-spin" /> Rendering diagram…
      </div>
    );
  }
  return <div className="overflow-x-auto" dangerouslySetInnerHTML={{ __html: svg }} />;
}
function ArtifactSection({ title, icon, markdown }: { title: string; icon: React.ReactNode; markdown: string }) {
  const segments = splitMermaid(markdown);
  return (
    <div className="border-b border-gray-800">
      <div className="px-4 py-2 text-[11px] font-semibold uppercase tracking-wide text-gray-500 inline-flex items-center gap-1.5">
        {icon} {title}
      </div>
      <div className="px-4 pb-3 space-y-2">
        {segments.map((seg, i) =>
          seg.type === 'mermaid' ? (
            <MermaidBlock key={i} code={seg.content} />
          ) : (
            seg.content.trim() !== '' && (
              <pre key={i} className="text-xs text-gray-300 bg-gray-800/40 rounded-lg px-3 py-2 whitespace-pre-wrap break-words max-h-72 overflow-y-auto">
                {seg.content}
              </pre>
            )
          )
        )}
      </div>
    </div>
  );
}