import { Fragment, useState, type DragEvent } from 'react';
import {
  AlignLeft,
  Calendar,
  CheckSquare,
  Folder,
  GripVertical,
  Hash,
  LayoutGrid,
  List,
  Mail,
  Plus,
  Radio,
  SlidersHorizontal,
  Trash2,
  Type,
  Upload
} from 'lucide-react';
import type { UiElement } from './FormRenderer';
import {
  PALETTE,
  choiceChildren,
  createPaletteElement,
  insertElement,
  isContainer,
  locate,
  moveElement,
  nextElementId,
  rawChildren,
  removeElement,
  syncRadioGroupName,
  updateElement,
  type DropTarget,
  type PageModel
} from './formModel';

// ═══════════════════════════════════════════════════════════
// FormDesigner — visual editor for a UIPage document: palette of
// field types, drag-to-composite canvas (HTML5 DnD, no new deps),
// reorder by drag, drop into Sections, and a property inspector.
// Mutations go through formModel so pageJson stays the source of
// truth shared with the JSON editor and the live preview.
// ═══════════════════════════════════════════════════════════

const DND_MIME = 'application/x-stepflow-form-element';
type DragPayload = { kind: 'new'; type: string } | { kind: 'move'; id: string };

type DropHint =
  | { kind: 'edge'; parentId: string | null; index: number }
  | { kind: 'inside'; id: string };

export interface FormDesignerProps {
  /** Parsed page document (from pageJson); null while invalid. */
  page: PageModel | null;
  /** Historical versions render without drag/edit affordances. */
  readOnly?: boolean;
  /** Emits the mutated document; the owner serializes to pageJson. */
  onChange: (next: PageModel) => void;
}

const TYPE_ICON: Record<string, typeof Type> = {
  TextBox: Type,
  Dropdown: List,
  Checkbox: CheckSquare,
  RadioButton: Radio,
  DatePicker: Calendar,
  Slider: SlidersHorizontal,
  FileUpload: Upload,
  Section: Folder,
  StaticText: AlignLeft,
  Grid: LayoutGrid,
  Wizard: LayoutGrid,
  Step: LayoutGrid,
  GridItem: LayoutGrid
};

function iconFor(el: UiElement) {
  if (el.Type === 'InputGroup') return el.InputElementType === 'Email' ? Mail : el.InputElementType === 'Number' ? Hash : Type;
  return TYPE_ICON[el.Type ?? ''] ?? Type;
}

function parsePayload(dt: DataTransfer): DragPayload | null {
  const raw = dt.getData(DND_MIME);
  if (!raw) return null;
  try {
    return JSON.parse(raw) as DragPayload;
  } catch {
    return null;
  }
}

/** True when `id` sits anywhere inside the subtree of `el` (move-into-own-child guard). */
function containsId(el: UiElement, id: string): boolean {
  for (const kid of rawChildren(el) ?? []) {
    if (String(kid.Id ?? '') === id) return true;
    if (containsId(kid, id)) return true;
  }
  return false;
}

export function FormDesigner({ page, readOnly = false, onChange }: FormDesignerProps) {
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [hint, setHint] = useState<DropHint | null>(null);

  const elements = page && Array.isArray(page.RootElements) ? (page.RootElements as UiElement[]) : [];
  const selected = page && selectedId ? locate(page, selectedId) : null;

  const startDragNew = (e: DragEvent, type: string) => {
    e.dataTransfer.setData(DND_MIME, JSON.stringify({ kind: 'new', type } satisfies DragPayload));
    e.dataTransfer.effectAllowed = 'copy';
  };
  const startDragMove = (e: DragEvent, id: string) => {
    e.dataTransfer.setData(DND_MIME, JSON.stringify({ kind: 'move', id } satisfies DragPayload));
    e.dataTransfer.effectAllowed = 'move';
  };

  /** Drop target from the pointer position over a row: before/after, or inside a container. */
  const targetForRow = (e: DragEvent, el: UiElement, index: number, parentId: string | null): DropTarget => {
    const rect = (e.currentTarget as HTMLElement).getBoundingClientRect();
    const y = (e.clientY - rect.top) / rect.height;
    if (isContainer(el) && y > 0.3 && y < 0.7) return { parentId: String(el.Id ?? ''), index: (rawChildren(el) ?? []).length };
    return { parentId, index: y < 0.5 ? index : index + 1 };
  };

  const hintForRow = (e: DragEvent, el: UiElement, index: number, parentId: string | null) => {
    const rect = (e.currentTarget as HTMLElement).getBoundingClientRect();
    const y = (e.clientY - rect.top) / rect.height;
    if (isContainer(el) && y > 0.3 && y < 0.7) setHint({ kind: 'inside', id: String(el.Id ?? '') });
    else setHint({ kind: 'edge', parentId, index: y < 0.5 ? index : index + 1 });
  };

  const applyDrop = (e: DragEvent, target: DropTarget) => {
    e.preventDefault();
    e.stopPropagation();
    setHint(null);
    if (!page) return;
    const payload = parsePayload(e.dataTransfer);
    if (!payload) return;
    if (payload.kind === 'new') {
      const el = createPaletteElement(payload.type, nextElementId(page));
      onChange(insertElement(page, el, target));
      setSelectedId(String(el.Id));
    } else {
      // Never move a container into its own subtree.
      const hit = locate(page, payload.id);
      if (hit && isContainer(hit.element) && containsId(hit.element, payload.id)) return;
      if (target.parentId !== null) {
        const parentHit = locate(page, target.parentId);
        if (parentHit && containsId(parentHit.element, payload.id)) return;
      }
      onChange(moveElement(page, payload.id, target));
      setSelectedId(payload.id);
    }
  };

  const renderList = (list: UiElement[], parentId: string | null) => (
    <>
      {list.map((el, i) => {
        const id = String(el.Id ?? '');
        const Icon = iconFor(el);
        const container = isContainer(el);
        const kids = container ? rawChildren(el) ?? [] : null;
        return (
          <Fragment key={id || i}>
            {hint?.kind === 'edge' && hint.parentId === parentId && hint.index === i && <div className="h-0.5 mx-1 rounded bg-emerald-400" />}
            <div
              draggable={!readOnly}
              onDragStart={(e) => !readOnly && startDragMove(e, id)}
              onDragOver={(e) => {
                if (readOnly) return;
                e.preventDefault();
                e.stopPropagation();
                hintForRow(e, el, i, parentId);
              }}
              onDrop={(e) => !readOnly && applyDrop(e, targetForRow(e, el, i, parentId))}
              onClick={() => setSelectedId(id)}
              className={`group flex items-center gap-2 px-2 py-1.5 rounded border cursor-pointer transition-colors ${
                selectedId === id
                  ? 'border-emerald-600 bg-emerald-950/30'
                  : 'border-gray-800 bg-gray-900/60 hover:border-gray-600'
              } ${readOnly ? 'cursor-default opacity-80' : ''}`}
            >
              {!readOnly && <GripVertical className="w-3.5 h-3.5 text-gray-600 shrink-0" />}
              <Icon className="w-3.5 h-3.5 text-emerald-400/80 shrink-0" />
              <span className="text-xs text-gray-200 truncate flex-1">{el.Label || el.Heading || el.Type || 'element'}</span>
              {el.Attribute ? (
                <span className="text-[9px] font-mono px-1 py-0.5 rounded bg-gray-800 text-gray-400 shrink-0">{el.Attribute}</span>
              ) : null}
              {container && (
                <span className="text-[9px] px-1 py-0.5 rounded bg-gray-800 text-gray-500 shrink-0">{kids?.length ?? 0} nested</span>
              )}
              <span className="text-[9px] text-gray-600 shrink-0">{el.Type}</span>
              {!readOnly && (
                <button
                  title="Remove element"
                  onClick={(e) => {
                    e.stopPropagation();
                    onChange(removeElement(page!, id));
                    if (selectedId === id) setSelectedId(null);
                  }}
                  className="opacity-0 group-hover:opacity-100 p-0.5 rounded text-gray-500 hover:text-red-400 transition-opacity"
                >
                  <Trash2 className="w-3.5 h-3.5" />
                </button>
              )}
            </div>
            {container && (
              <div
                onDragOver={(e) => {
                  if (readOnly) return;
                  e.preventDefault();
                  e.stopPropagation();
                  setHint({ kind: 'inside', id });
                }}
                onDrop={(e) => !readOnly && applyDrop(e, { parentId: id, index: (rawChildren(el) ?? []).length })}
                className={`ml-4 mt-1 mb-1 pl-2 border-l space-y-1 py-1 ${
                  hint?.kind === 'inside' && hint.id === id ? 'border-emerald-500 bg-emerald-500/5' : 'border-gray-800'
                }`}
              >
                {renderList(kids ?? [], id)}
                {(kids ?? []).length === 0 && (
                  <p className="text-[10px] text-gray-600 italic py-1">Drop fields inside to nest them.</p>
                )}
              </div>
            )}
          </Fragment>
        );
      })}
      {hint?.kind === 'edge' && hint.parentId === parentId && hint.index === list.length && <div className="h-0.5 mx-1 rounded bg-emerald-400" />}
    </>
  );

  return (
    <div className="flex flex-1 min-h-0">
      {/* Palette */}
      {!readOnly && (
        <div className="w-40 shrink-0 border-r border-gray-800 bg-gray-900/40 overflow-y-auto p-2 space-y-1">
          <p className="text-[10px] font-semibold text-gray-500 uppercase tracking-wide px-1 pb-1">Fields</p>
          {PALETTE.map((p) => (
            <div
              key={p.type}
              draggable
              onDragStart={(e) => startDragNew(e, p.type)}
              title={`Drag onto the canvas — ${p.hint}`}
              className="flex items-center gap-2 px-2 py-1.5 rounded border border-gray-800 bg-gray-900 text-gray-300 hover:border-emerald-700 hover:text-white cursor-grab active:cursor-grabbing select-none"
            >
              <GripVertical className="w-3 h-3 text-gray-600 shrink-0" />
              <span className="text-xs truncate">{p.label}</span>
            </div>
          ))}
        </div>
      )}

      {/* Canvas */}
      <div className="flex-1 min-w-0 overflow-y-auto p-3" onDragOver={(e) => !readOnly && e.preventDefault()} onDrop={() => setHint(null)}>
        <div className="space-y-1">
          {elements.length === 0 ? (
            <div
              onDragOver={(e) => {
                if (readOnly) return;
                e.preventDefault();
                setHint({ kind: 'edge', parentId: null, index: 0 });
              }}
              onDrop={(e) => !readOnly && applyDrop(e, { parentId: null, index: 0 })}
              className={`h-40 flex items-center justify-center rounded-lg border-2 border-dashed text-xs ${
                hint?.kind === 'edge' && hint.parentId === null ? 'border-emerald-500 text-emerald-300' : 'border-gray-800 text-gray-500'
              }`}
            >
              {readOnly ? 'No elements in this version.' : 'Drag fields here from the palette.'}
            </div>
          ) : (
            <>
              {renderList(elements, null)}
              {!readOnly && (
                <div
                  onDragOver={(e) => {
                    e.preventDefault();
                    setHint({ kind: 'edge', parentId: null, index: elements.length });
                  }}
                  onDrop={(e) => applyDrop(e, { parentId: null, index: elements.length })}
                  className="h-6 rounded border border-dashed border-gray-800/60"
                />
              )}
            </>
          )}
        </div>
      </div>

      {/* Inspector */}
      {selected && (
        <Inspector
          element={selected.element}
          page={page!}
          readOnly={readOnly}
          onPatch={(patch) => onChange(updateElement(page!, String(selected.element.Id ?? ''), patch))}
          onRemove={() => {
            onChange(removeElement(page!, String(selected.element.Id ?? '')));
            setSelectedId(null);
          }}
        />
      )}
    </div>
  );
}

// ── Property inspector ──────────────────────────────────────────────────────

interface InspectorProps {
  element: UiElement;
  page: PageModel;
  readOnly: boolean;
  onPatch: (patch: Partial<UiElement>) => void;
  onRemove: () => void;
}

const inputCls =
  'w-full bg-gray-800 border border-gray-700 rounded px-2 py-1 text-xs text-gray-200 focus:outline-none focus:border-emerald-500 disabled:opacity-50';

function Field({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <label className="block">
      <span className="block text-[10px] text-gray-500 mb-0.5">{label}</span>
      {children}
    </label>
  );
}

function Inspector({ element, page, readOnly, onPatch, onRemove }: InspectorProps) {
  const isRadioGroup = element.Type === 'RadioButton' && choiceChildren(element).length > 0;
  const isDropdown = element.Type === 'Dropdown';

  const patchChoice = (index: number, patch: Partial<UiElement>) => {
    const kids = [...(rawChildren(element) ?? [])];
    const choices = choiceChildren(element);
    const target = choices[index];
    const pos = kids.indexOf(target);
    kids[pos] = { ...target, ...patch };
    onPatch({ Children: kids });
  };

  const addChoice = () => {
    const kids = [...(rawChildren(element) ?? [])];
    const id = nextElementId(page) * 100 + kids.length + 1;
    if (isDropdown) kids.push({ Id: id, Type: 'DropdownOption', Value: `v${kids.length + 1}`, DisplayText: `Option ${kids.length + 1}` });
    else kids.push({ Id: id, Type: 'RadioButton', Label: `Option ${kids.length + 1}`, GroupName: element.GroupName });
    onPatch({ Children: kids });
  };

  const choices = choiceChildren(element);

  return (
    <div className="w-64 shrink-0 border-l border-gray-800 bg-gray-900/40 overflow-y-auto p-3 space-y-2.5">
      <div className="flex items-center justify-between">
        <p className="text-[10px] font-semibold text-gray-500 uppercase tracking-wide">Element · {element.Type}</p>
        {!readOnly && (
          <button title="Remove element" onClick={onRemove} className="p-1 rounded text-gray-500 hover:text-red-400 transition-colors">
            <Trash2 className="w-3.5 h-3.5" />
          </button>
        )}
      </div>

      {element.Type !== 'StaticText' && element.Type !== 'Section' && (
        <Field label="Label">
          <input className={inputCls} value={String(element.Label ?? '')} disabled={readOnly} onChange={(e) => onPatch({ Label: e.target.value })} />
        </Field>
      )}
      {element.Type === 'Section' && (
        <Field label="Heading">
          <input className={inputCls} value={String(element.Heading ?? '')} disabled={readOnly} onChange={(e) => onPatch({ Heading: e.target.value })} />
        </Field>
      )}
      {element.Type !== 'StaticText' && (
        <Field label="Attribute (value key)">
          <input className={inputCls} placeholder="e.g. Name" value={String(element.Attribute ?? '')} disabled={readOnly} onChange={(e) => onPatch({ Attribute: e.target.value })} />
        </Field>
      )}
      <Field label="Help text">
        <input className={inputCls} value={String(element.Description ?? '')} disabled={readOnly} onChange={(e) => onPatch({ Description: e.target.value })} />
      </Field>

      {element.Type === 'TextBox' && (
        <>
          <Field label="Placeholder">
            <input className={inputCls} value={String(element.Placeholder ?? '')} disabled={readOnly} onChange={(e) => onPatch({ Placeholder: e.target.value })} />
          </Field>
          <Field label="Max length">
            <input
              type="number"
              className={inputCls}
              value={element.MaxLength === undefined ? '' : String(element.MaxLength)}
              disabled={readOnly}
              onChange={(e) => onPatch({ MaxLength: e.target.value === '' ? undefined : Number(e.target.value) })}
            />
          </Field>
        </>
      )}

      {element.Type === 'InputGroup' && (
        <Field label="Input type">
          <select
            className={inputCls}
            value={String(element.InputElementType ?? 'Text')}
            disabled={readOnly}
            onChange={(e) => onPatch({ InputElementType: e.target.value as UiElement['InputElementType'] })}
          >
            {['Text', 'Email', 'Number', 'Url'].map((t) => (
              <option key={t} value={t}>{t}</option>
            ))}
          </select>
        </Field>
      )}

      {isRadioGroup && (
        <Field label="Group name">
          <input
            className={inputCls}
            value={String(element.GroupName ?? '')}
            disabled={readOnly}
            onChange={(e) => onPatch(syncRadioGroupName({ ...element, GroupName: e.target.value }))}
          />
        </Field>
      )}

      {(isDropdown || isRadioGroup) && (
        <div>
          <span className="block text-[10px] text-gray-500 mb-1">{isDropdown ? 'Options' : 'Choices'}</span>
          <div className="space-y-1.5">
            {choices.map((c, i) => (
              <div key={String(c.Id ?? i)} className="flex items-center gap-1">
                {isDropdown ? (
                  <>
                    <input
                      className={`${inputCls} flex-1`}
                      placeholder="value"
                      value={String(c.Value ?? '')}
                      disabled={readOnly}
                      onChange={(e) => patchChoice(i, { Value: e.target.value })}
                    />
                    <input
                      className={`${inputCls} flex-1`}
                      placeholder="display"
                      value={String(c.DisplayText ?? '')}
                      disabled={readOnly}
                      onChange={(e) => patchChoice(i, { DisplayText: e.target.value })}
                    />
                  </>
                ) : (
                  <input
                    className={`${inputCls} flex-1`}
                    value={String(c.Label ?? '')}
                    disabled={readOnly}
                    onChange={(e) => patchChoice(i, { Label: e.target.value })}
                  />
                )}
                {!readOnly && (
                  <button
                    title="Remove option"
                    onClick={() => onPatch({ Children: (rawChildren(element) ?? []).filter((k) => k !== c) })}
                    className="p-1 rounded text-gray-500 hover:text-red-400 transition-colors"
                  >
                    <Trash2 className="w-3 h-3" />
                  </button>
                )}
              </div>
            ))}
            {!readOnly && (
              <button onClick={addChoice} className="flex items-center gap-1 px-2 py-1 rounded bg-gray-800 hover:bg-gray-700 text-gray-300 text-[10px] transition-colors">
                <Plus className="w-3 h-3" /> Add option
              </button>
            )}
          </div>
        </div>
      )}

      {element.Type === 'DatePicker' && (
        <>
          <Field label="Min date">
            <input type="date" className={inputCls} value={String(element.MinDate ?? '').slice(0, 10)} disabled={readOnly} onChange={(e) => onPatch({ MinDate: e.target.value })} />
          </Field>
          <Field label="Max date">
            <input type="date" className={inputCls} value={String(element.MaxDate ?? '').slice(0, 10)} disabled={readOnly} onChange={(e) => onPatch({ MaxDate: e.target.value })} />
          </Field>
        </>
      )}

      {element.Type === 'Slider' && (
        <div className="grid grid-cols-3 gap-1.5">
          <Field label="Min">
            <input type="number" className={inputCls} value={String(element.MinValue ?? 0)} disabled={readOnly} onChange={(e) => onPatch({ MinValue: Number(e.target.value) })} />
          </Field>
          <Field label="Max">
            <input type="number" className={inputCls} value={String(element.MaxValue ?? 100)} disabled={readOnly} onChange={(e) => onPatch({ MaxValue: Number(e.target.value) })} />
          </Field>
          <Field label="Step">
            <input type="number" className={inputCls} value={String(element.Step ?? 1)} disabled={readOnly} onChange={(e) => onPatch({ Step: Number(e.target.value) })} />
          </Field>
        </div>
      )}
    </div>
  );
}