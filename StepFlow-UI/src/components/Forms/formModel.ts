import type { UiElement } from './FormRenderer';

// ═══════════════════════════════════════════════════════════
// formModel — pure helpers over a UIPage document (pageJson parsed).
// The JSON string in FormBuilderWindow stays the single source of
// truth; every mutation here works on a deep clone and returns the
// new document, so the visual designer and the JSON editor can never
// drift apart.
// ═══════════════════════════════════════════════════════════

export type PageModel = Record<string, unknown>;

/** Where a dragged element should land: inside a container (Section/Grid/…) or at root. */
export interface DropTarget {
  /** Container element Id, or null for the RootElements list. */
  parentId: string | null;
  index: number;
}

export interface LocatedElement {
  element: UiElement;
  /** Array the element currently lives in (null when not found). */
  parent: UiElement[] | null;
  index: number;
  parentId: string | null;
}

export function clonePage<T>(page: T): T {
  return JSON.parse(JSON.stringify(page)) as T;
}

export function rootElements(page: PageModel | null): UiElement[] {
  if (!page) return [];
  return Array.isArray(page.RootElements) ? (page.RootElements as UiElement[]) : [];
}

function rootList(page: PageModel): UiElement[] {
  if (!Array.isArray(page.RootElements)) page.RootElements = [];
  return page.RootElements as UiElement[];
}

/** Types whose Children render as nested controls (vs. option lists like DropdownOption). */
export function isContainer(el: UiElement): boolean {
  switch (el.Type) {
    case 'Section':
    case 'Grid':
    case 'Wizard':
    case 'Step':
    case 'GridItem':
      return true;
    default:
      return false;
  }
}

/** Children as-is, without creating anything (safe for read-only scans). */
export function rawChildren(el: UiElement): UiElement[] | null {
  return Array.isArray(el.Children) ? (el.Children as UiElement[]) : null;
}

/** Children of a container, creating the array on first use. */
function childrenOf(el: UiElement): UiElement[] {
  let kids = rawChildren(el);
  if (!kids) {
    kids = [];
    el.Children = kids;
  }
  return kids;
}

export function locate(page: PageModel | null, id: string): LocatedElement | null {
  const walk = (list: UiElement[], parentId: string | null): LocatedElement | null => {
    for (let i = 0; i < list.length; i++) {
      const el = list[i];
      if (String(el.Id ?? '') === id) return { element: el, parent: list, index: i, parentId };
      if (isContainer(el)) {
        const kids = rawChildren(el);
        if (kids) {
          const hit = walk(kids, String(el.Id ?? ''));
          if (hit) return hit;
        }
      }
    }
    return null;
  };
  return walk(rootElements(page), null);
}

function listFor(page: PageModel, target: DropTarget): UiElement[] {
  if (target.parentId === null) return rootList(page);
  const hit = locate(page, target.parentId);
  if (!hit || !isContainer(hit.element)) throw new Error(`drop parent "${target.parentId}" is not a container`);
  return childrenOf(hit.element);
}

export function insertElement(page: PageModel, el: UiElement, target: DropTarget): PageModel {
  const next = clonePage(page);
  const list = listFor(next, target);
  const idx = Math.max(0, Math.min(target.index, list.length));
  list.splice(idx, 0, el);
  return next;
}

export function removeElement(page: PageModel, id: string): PageModel {
  const next = clonePage(page);
  const hit = locate(next, id);
  if (!hit || !hit.parent) return next;
  hit.parent.splice(hit.index, 1);
  return next;
}

/** Move within or across lists; keeps the target index meaningful after removal. */
export function moveElement(page: PageModel, id: string, target: DropTarget): PageModel {
  const next = clonePage(page);
  const hit = locate(next, id);
  if (!hit || !hit.parent) return next;
  const el = hit.element;
  const sameList = target.parentId === hit.parentId;
  let idx = target.index;
  hit.parent.splice(hit.index, 1);
  if (sameList && hit.index < idx) idx -= 1;
  const list = listFor(next, target);
  idx = Math.max(0, Math.min(idx, list.length));
  list.splice(idx, 0, el);
  return next;
}

export function updateElement(page: PageModel, id: string, patch: Partial<UiElement>): PageModel {
  const next = clonePage(page);
  const hit = locate(next, id);
  if (!hit) return next;
  Object.assign(hit.element, patch);
  return next;
}

/** Largest numeric Id anywhere in the tree + 1 (palette elements need unique keys). */
export function nextElementId(page: PageModel | null): number {
  let max = 0;
  const walk = (list: UiElement[]) => {
    for (const el of list) {
      const n = Number(el.Id);
      if (Number.isFinite(n) && n > max) max = n;
      const kids = rawChildren(el);
      if (kids) walk(kids);
    }
  };
  walk(rootElements(page));
  return max + 1;
}

// ── Palette ─────────────────────────────────────────────────────────────────

export interface PaletteItem {
  type: string;
  label: string;
  /** Short hint shown under the chip name. */
  hint: string;
}

export const PALETTE: PaletteItem[] = [
  { type: 'TextBox', label: 'Text', hint: 'single-line input' },
  { type: 'InputGroup:Email', label: 'Email', hint: 'validated email' },
  { type: 'InputGroup:Number', label: 'Number', hint: 'validated number' },
  { type: 'Dropdown', label: 'Dropdown', hint: 'choice list' },
  { type: 'Checkbox', label: 'Checkbox', hint: 'yes/no' },
  { type: 'RadioButtonGroup', label: 'Radio group', hint: 'pick one' },
  { type: 'DatePicker', label: 'Date', hint: 'calendar' },
  { type: 'Slider', label: 'Slider', hint: 'range' },
  { type: 'FileUpload', label: 'File', hint: 'attachment' },
  { type: 'Section', label: 'Section', hint: 'grouping box' },
  { type: 'StaticText', label: 'Help text', hint: 'static label' }
];

/** Build a fresh element for a palette entry; option children get Ids off the `id*100` block. */
export function createPaletteElement(type: string, id: number): UiElement {
  switch (type) {
    case 'TextBox':
      return { Id: id, Type: 'TextBox', Label: 'Text field', Attribute: '' };
    case 'InputGroup:Email':
      return { Id: id, Type: 'InputGroup', InputElementType: 'Email', Label: 'Email', Attribute: '' };
    case 'InputGroup:Number':
      return { Id: id, Type: 'InputGroup', InputElementType: 'Number', Label: 'Number', Attribute: '' };
    case 'Dropdown':
      return {
        Id: id,
        Type: 'Dropdown',
        Label: 'Dropdown',
        Attribute: '',
        Children: [
          { Id: id * 100 + 1, Type: 'DropdownOption', Value: 'a', DisplayText: 'Option A' },
          { Id: id * 100 + 2, Type: 'DropdownOption', Value: 'b', DisplayText: 'Option B' }
        ]
      };
    case 'Checkbox':
      return { Id: id, Type: 'Checkbox', Label: 'Checkbox', Attribute: '' };
    case 'RadioButtonGroup': {
      const groupName = `group-${id}`;
      return {
        Id: id,
        Type: 'RadioButton',
        Label: 'Radio group',
        Attribute: '',
        GroupName: groupName,
        Children: [
          { Id: id * 100 + 1, Type: 'RadioButton', Label: 'Option 1', GroupName: groupName },
          { Id: id * 100 + 2, Type: 'RadioButton', Label: 'Option 2', GroupName: groupName }
        ]
      };
    }
    case 'DatePicker':
      return { Id: id, Type: 'DatePicker', Label: 'Date', Attribute: '' };
    case 'Slider':
      return { Id: id, Type: 'Slider', Label: 'Slider', Attribute: '', MinValue: 0, MaxValue: 100, Step: 1 };
    case 'FileUpload':
      return { Id: id, Type: 'FileUpload', Label: 'Attachment', Attribute: '' };
    case 'Section':
      return { Id: id, Type: 'Section', Label: 'Section', Heading: 'Section', Children: [] };
    case 'StaticText':
      return { Id: id, Type: 'StaticText', Label: 'Help text' };
    default:
      return { Id: id, Type: 'TextBox', Label: type, Attribute: '' };
  }
}

/** Radio options must share the parent's GroupName for the renderer to group them. */
export function syncRadioGroupName(el: UiElement): UiElement {
  if (el.Type !== 'RadioButton') return el;
  const kids = rawChildren(el);
  if (!kids) return el;
  for (const kid of kids) kid.GroupName = el.GroupName;
  return el;
}

/** Option rows (dropdown options / radio choices) of a choice element. */
export function choiceChildren(el: UiElement): UiElement[] {
  const kids = rawChildren(el);
  if (!kids) return [];
  return kids.filter((c) => c.Type === 'DropdownOption' || c.Type === 'RadioButton');
}