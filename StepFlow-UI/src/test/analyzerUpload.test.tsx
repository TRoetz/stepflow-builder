import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { AnalyzerPanel } from '@components/Analyzer/AnalyzerPanel';

// The panel only talks to the backend through AnalyzerService; stub the whole
// service so the test exercises the component's staging logic, not fetch.
const { uploadSpy, startSpy } = vi.hoisted(() => ({
  uploadSpy: vi.fn(
    async (_files: File[]): Promise<{ uploadId: string; root: string }> => ({ uploadId: 'up-1', root: 'C:/staged/up-1' })
  ),
  startSpy: vi.fn(async (): Promise<{ id: string }> => ({ id: 'sess-1' })),
}));

vi.mock('@services/analyzerService', () => ({
  AnalyzerService: {
    list: vi.fn(async () => []),
    get: vi.fn(async () => null),
    start: startSpy,
    upload: uploadSpy,
    remove: vi.fn(async () => {}),
  },
}));

const filesInput = () => document.querySelectorAll<HTMLInputElement>('input[type="file"]')[0];
const stagedLine = () => screen.getByText(/\d+ files? staged/);

beforeEach(() => {
  vi.clearAllMocks();
});

describe('AnalyzerPanel upload staging', () => {
  it('lists uploaded files, dedupes re-uploads, and starts against the staged copy', async () => {
    const user = userEvent.setup();
    render(<AnalyzerPanel onClose={() => undefined} />);

    await user.click(screen.getByRole('button', { name: /new analysis/i }));
    const input = filesInput();
    expect(input).toBeTruthy();

    await user.upload(input, new File(['# notes'], 'notes.md', { type: 'text/markdown' }));
    expect(stagedLine().textContent).toContain('1 file staged');
    expect(screen.getByText('notes.md')).toBeTruthy();

    // Re-picking the same file (same name + size) must not double-list it.
    await user.upload(input, new File(['# notes'], 'notes.md'));
    expect(stagedLine().textContent).toContain('1 file staged');

    await user.click(screen.getByRole('button', { name: /start analysis/i }));
    await waitFor(() => expect(uploadSpy).toHaveBeenCalledTimes(1));
    const uploaded = uploadSpy.mock.calls[0][0];
    expect(uploaded.map((f) => f.name)).toEqual(['notes.md']);
    await waitFor(() => expect(startSpy).toHaveBeenCalledWith('C:/staged/up-1', undefined));
    // Form closes and the staged list is cleared after a successful start.
    await waitFor(() => expect(screen.queryByText(/\d+ files? staged/)).toBeNull());
  });

  it('removes a staged file with its row button', async () => {
    const user = userEvent.setup();
    render(<AnalyzerPanel onClose={() => undefined} />);
    await user.click(screen.getByRole('button', { name: /new analysis/i }));

    await user.upload(filesInput(), new File(['a'], 'a.txt'));
    await user.upload(filesInput(), new File(['bb'], 'deep/b.txt'));
    expect(stagedLine().textContent).toContain('2 files staged');

    await user.click(screen.getAllByTitle('Remove')[0]);
    expect(stagedLine().textContent).toContain('1 file staged');
    expect(screen.queryByText('a.txt')).toBeNull();
  });
});