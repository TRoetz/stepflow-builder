import { create } from 'zustand';
import { Node, NodeChange, applyNodeChanges } from '@xyflow/react';
import { schemaById } from '@schemas/index';
import { useEdgeStore } from '@stores/useEdgeStore';
import { NodeData } from '@schema-types/schema';
import { useUndoRedoStore } from '@stores/useUndoRedoStore';

// ── Step naming ──
// The node id doubles as the ASL state key, so it must be a meaningful, readable
// business name (the naming contract FlowNamingValidator enforces on every save).
const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** True for raw UUID strings (legacy node/state keys). */
export const isUuid = (value: string): boolean => UUID_RE.test(value);

/** Slug a human label into a readable state key ("SQL Query" → "SQL-Query"). */
export function slugifyStateName(label: string): string {
  return String(label ?? '').replace(/[^A-Za-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
}

/** Uniquified state key: appends -2, -3 … until unused within the supplied set. */
export function uniqueStateKey(base: string, taken: Set<string>): string {
  const candidate = slugifyStateName(base) || 'Step';
  if (!taken.has(candidate)) return candidate;
  for (let i = 2; ; i++) {
    const suffixed = `${candidate}-${i}`;
    if (!taken.has(suffixed)) return suffixed;
  }
}

// ── Extended Node with schema data ──
export type StepNode = Node<NodeData>;

interface NodeState {
  nodes: StepNode[];
  selectedNodeId: string | null;
  onNodesChange: (changes: NodeChange[]) => void;
  /** Adds a node from a schema and returns it (null if the schema is unknown). */
  addNode: (
    schemaId: string,
    position?: { x: number; y: number }
  ) => StepNode | null;
  removeNode: (nodeId: string) => void;
  updateNodeData: (nodeId: string, data: Partial<NodeData>) => void;
  setSelectedNode: (nodeId: string | null) => void;
  getSelectedNode: () => StepNode | undefined;
  duplicateNode: (nodeId: string) => void;
  /** Re-keys a node and every edge endpoint — keeps node id == ASL state key == readable name. */
  renameNodeId: (oldId: string, newId: string) => void;
  clearNodes: () => void;
}

// Take one undo snapshot per drag gesture, not per drag-move event.
let dragSnapshotTaken = false;

export const useNodeStore = create<NodeState>((set, get) => ({
  nodes: [],
  selectedNodeId: null,

  // ── Node Change Handler (xyflow) ──
  onNodesChange: (changes: NodeChange[]) => {
    if (changes.some((c) => c.type === 'remove')) {
      useUndoRedoStore.getState().pushSnapshot();
    }
    if (changes.some((c) => c.type === 'position' && c.dragging === true)) {
      if (!dragSnapshotTaken) {
        useUndoRedoStore.getState().pushSnapshot();
        dragSnapshotTaken = true;
      }
    } else if (changes.some((c) => c.type === 'position' && c.dragging === false)) {
      dragSnapshotTaken = false;
    }
    set({
      nodes: applyNodeChangesWithSchema(changes, get().nodes),
    });
  },

  // ── Add Node from Schema ──
  addNode: (schemaId: string, position?: { x: number; y: number }) => {
    const schema = schemaById.get(schemaId);
    if (!schema) {
      console.warn(`Schema not found: ${schemaId}`);
      return null;
    }

    // Snapshot before mutation so undo() removes the added node.
    useUndoRedoStore.getState().pushSnapshot();

    const defaultConfig: Record<string, unknown> = {};
    for (const field of schema.configFields) {
      if (field.default !== undefined) {
        defaultConfig[field.id] = field.default;
      }
    }

    const newNode: StepNode = {
      id: uniqueStateKey(schema.name, new Set(get().nodes.map((n) => n.id))),
      type: schemaId,
      position: position ?? { x: 250, y: 150 },
      data: {
        schemaId,
        label: schema.name,
        color: schema.color,
        description: schema.description,
        configuration: defaultConfig,
        isCollapsed: false,
        isDisabled: false,
      },
    };

    set({
      nodes: [...get().nodes, newNode],
    });

    return newNode;
  },

  // ── Remove Node ──
  removeNode: (nodeId: string) => {
    // Snapshot BEFORE removing the node and its cascaded edges.
    useUndoRedoStore.getState().pushSnapshot();
    set({
      nodes: get().nodes.filter((n) => n.id !== nodeId),
      selectedNodeId: get().selectedNodeId === nodeId ? null : get().selectedNodeId,
    });
    // Remove every edge touching this node so no dangling edges remain.
    useEdgeStore.getState().removeEdgesByNodeId(nodeId);
  },

  // ── Update Node Data ──
  updateNodeData: (nodeId: string, data: Partial<NodeData>) => {
    // One undo step per field edit: consecutive keystrokes in the same field
    // coalesce instead of producing a snapshot per character.
    const coalesceKey = `${nodeId}:${Object.keys(data).sort().join(',')}`;
    useUndoRedoStore.getState().pushSnapshot(coalesceKey);
    set({
      nodes: get().nodes.map((node) =>
        node.id === nodeId
          ? { ...node, data: { ...node.data, ...data } }
          : node
      ),
    });
  },

  // ── Set Selected Node ──
  setSelectedNode: (nodeId: string | null) => {
    set({ selectedNodeId: nodeId });
  },

  // ── Get Selected Node ──
  getSelectedNode: () => {
    return get().nodes.find((n) => n.id === get().selectedNodeId);
  },

  // ── Duplicate Node ──
  duplicateNode: (nodeId: string) => {

    // Snapshot before duplication so undo() removes the copy.
    useUndoRedoStore.getState().pushSnapshot();
    const source = get().nodes.find((n) => n.id === nodeId);
    if (!source) return;

    const newNode: StepNode = {
      ...source,
      id: uniqueStateKey(`${source.data.label} (copy)`, new Set(get().nodes.map((n) => n.id))),
      position: {
        x: source.position.x + 20,
        y: source.position.y + 20,
      },
      data: {
        ...source.data,
        label: `${source.data.label} (copy)`,
      },
    };

    set({
      nodes: [...get().nodes, newNode],
    });
  },


  // ── Rename Node Id ──
  renameNodeId: (oldId: string, newId: string) => {
    if (oldId === newId) return;
    if (get().nodes.some((n) => n.id === newId)) return;
    // Snapshot so undo() restores the previous key and its edge endpoints.
    useUndoRedoStore.getState().pushSnapshot();
    set({
      nodes: get().nodes.map((n) => (n.id === oldId ? { ...n, id: newId } : n)),
      selectedNodeId: get().selectedNodeId === oldId ? newId : get().selectedNodeId,
    });
    useEdgeStore.getState().renameEndpoints(oldId, newId);
  },
  // ── Clear Nodes ──
  clearNodes: () => {
    // Snapshot first: imports/project loads call this before replacing the
    // canvas, so the previous work stays recoverable via undo.
    useUndoRedoStore.getState().pushSnapshot();
    set({ nodes: [], selectedNodeId: null });
  },
}));

// ── Apply Node Changes (uses ReactFlow's built-in utility) ─
function applyNodeChangesWithSchema(
  changes: NodeChange[],
  nodes: StepNode[]
): StepNode[] {
  // Use ReactFlow's applyNodeChanges to properly handle all change types
  // including remove, position, dimensions, select, resize, extent, etc.
  return applyNodeChanges(changes, nodes) as StepNode[];
}
