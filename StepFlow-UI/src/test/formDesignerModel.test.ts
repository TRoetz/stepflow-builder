import { describe, expect, it } from 'vitest';
import {
  choiceChildren,
  createPaletteElement,
  insertElement,
  locate,
  moveElement,
  nextElementId,
  rawChildren,
  removeElement,
  rootElements,
  syncRadioGroupName,
  updateElement,
  type PageModel
} from '../components/Forms/formModel';

const page = (ids: number[]): PageModel => ({
  Id: 1,
  RootElements: ids.map((id) => ({ Id: id, Type: 'TextBox', Label: `f${id}` }))
});

describe('formModel', () => {
  it('inserts into root and into a section, keeping ids unique', () => {
    let p = page([10, 11]);
    p = insertElement(p, { Id: 12, Type: 'Section', Heading: 'Box', Children: [] }, { parentId: null, index: 1 });
    p = insertElement(p, { Id: 13, Type: 'TextBox', Label: 'nested' }, { parentId: '12', index: 0 });
    expect(rootElements(p).map((e) => e.Id)).toEqual([10, 12, 11]);
    expect(rawChildren(rootElements(p)[1])?.map((e) => e.Id)).toEqual([13]);
    expect(locate(p, '13')?.parentId).toBe('12');
    expect(nextElementId(p)).toBe(14);
  });

  it('clamps out-of-range insert indices', () => {
    const p = insertElement(page([10]), { Id: 11, Type: 'StaticText', Label: 'x' }, { parentId: null, index: 99 });
    expect(rootElements(p).map((e) => e.Id)).toEqual([10, 11]);
  });

  it('moves within a list adjusting for the removed slot', () => {
    const p = moveElement(page([10, 11, 12]), '10', { parentId: null, index: 2 });
    expect(rootElements(p).map((e) => e.Id)).toEqual([11, 10, 12]);
  });

  it('moves across lists into a container', () => {
    let p = page([10, 11]);
    p = insertElement(p, { Id: 20, Type: 'Section', Heading: 'Box', Children: [] }, { parentId: null, index: 2 });
    p = moveElement(p, '11', { parentId: '20', index: 0 });
    expect(rootElements(p).map((e) => e.Id)).toEqual([10, 20]);
    expect(rawChildren(rootElements(p)[1])?.map((e) => e.Id)).toEqual([11]);
  });

  it('removes nested elements and never mutates the input page', () => {
    let p = page([10]);
    p = insertElement(p, { Id: 20, Type: 'Section', Heading: 'Box', Children: [] }, { parentId: null, index: 1 });
    p = insertElement(p, { Id: 21, Type: 'Checkbox', Label: 'c' }, { parentId: '20', index: 0 });
    const before = JSON.stringify(p);
    const removed = removeElement(p, '21');
    expect(JSON.stringify(p)).toBe(before);
    expect(locate(removed, '21')).toBeNull();
    expect(rootElements(removed)).toHaveLength(2);
  });

  it('patches elements in place on a clone', () => {
    const p = updateElement(page([10]), '10', { Attribute: 'Name', Label: 'Renamed' });
    const el = rootElements(p)[0];
    expect(el.Attribute).toBe('Name');
    expect(el.Label).toBe('Renamed');
  });

  it('nextElementId scans nested option ids', () => {
    const p = createPaletteElement('Dropdown', 7);
    expect(nextElementId({ RootElements: [p] })).toBe(702 + 1);
  });

  it('palette defaults render valid choice structures', () => {
    const dd = createPaletteElement('Dropdown', 3);
    expect(choiceChildren(dd)).toHaveLength(2);
    expect(new Set(choiceChildren(dd).map((c) => String(c.Id))).size).toBe(2);

    const radio = createPaletteElement('RadioButtonGroup', 4);
    const kids = rawChildren(radio) ?? [];
    expect(kids.every((k) => k.GroupName === radio.GroupName && k.GroupName !== '')).toBe(true);

    const renamed = syncRadioGroupName({ ...radio, GroupName: 'renamed' });
    expect((rawChildren(renamed) ?? []).every((k) => k.GroupName === 'renamed')).toBe(true);
  });

  it('does not treat dropdown/radio option lists as containers', () => {
    const dd = createPaletteElement('Dropdown', 3);
    const p = { RootElements: [dd] } as PageModel;
    expect(locate(p, String(Number(dd.Id) * 100 + 1))).toBeNull();
  });
});