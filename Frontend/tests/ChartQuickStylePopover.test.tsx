import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ChartStyleConfig } from '../src/features/charts/types';
import ChartQuickStylePopover from '../src/features/components/ChartQuickStylePopover';

const mocks = vi.hoisted(() => ({ updateChartStyle: vi.fn() }));

vi.mock('../src/lib/api/charts', () => ({
  updateChartStyle: mocks.updateChartStyle,
}));

vi.mock('../src/features/charts/registry', () => ({
  get: () => ({
    id: 'bar',
    label: 'Bar',
    params: [],
    variants: [{ id: 'default', label: 'Default', description: '' }],
    render: () => null,
  }),
}));

vi.mock('../src/features/components/ChartColorEditor', () => ({
  default: ({
    value,
    onChange,
  }: {
    value: ChartStyleConfig;
    onChange: (next: ChartStyleConfig) => void;
  }) => (
    <div>
      <output data-testid="draft-style">{JSON.stringify(value)}</output>
      <button type="button" onClick={() => onChange({ ...value, colors: ['#999999'] })}>
        Edit draft
      </button>
    </div>
  ),
}));

vi.mock('@/components/ui/popover', () => ({
  Popover: ({
    children,
    onOpenChange,
  }: {
    children: React.ReactNode;
    onOpenChange: (open: boolean) => void;
  }) => (
    <div>
      <button type="button" onClick={() => onOpenChange(true)}>Open popover</button>
      <button type="button" onClick={() => onOpenChange(false)}>Close popover</button>
      {children}
    </div>
  ),
  PopoverTrigger: ({ children }: { children: React.ReactNode }) => <>{children}</>,
  PopoverContent: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
}));

vi.mock('sonner', () => ({
  toast: { error: vi.fn(), success: vi.fn(), warning: vi.fn() },
}));

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function response(styleConfig: ChartStyleConfig) {
  return {
    id: 'chart-1',
    title: 'Chart',
    chartType: 'bar',
    xAxis: 'x',
    yAxis: ['y'],
    aggregation: 'sum',
    groupBy: null,
    sqlQuery: 'SELECT x, y FROM t',
    connectionId: null,
    datasetId: null,
    tableName: null,
    createdAt: '',
    folderId: null,
    styleConfig,
  };
}

function renderPopover(onApplyPalette: ReturnType<typeof vi.fn>, onSaved = vi.fn()) {
  render(
    <ChartQuickStylePopover
      chartId="chart-1"
      chartType="bar"
      styleConfig={{ palette: 'default', colors: ['#111111'] }}
      onSaved={onSaved}
      onApplyPalette={onApplyPalette}
    />,
  );
  fireEvent.click(screen.getByRole('button', { name: 'Open popover' }));
  return onSaved;
}

describe('ChartQuickStylePopover apply palette to all', () => {
  beforeEach(() => {
    mocks.updateChartStyle.mockReset();
  });

  it('cancels a pending autosave and synchronizes draft/last-saved state on close', async () => {
    const applied = deferred<ChartStyleConfig>();
    const onApply = vi.fn(() => applied.promise);
    const onSaved = renderPopover(onApply);

    fireEvent.click(screen.getByRole('button', { name: 'Edit draft' }));
    fireEvent.click(screen.getByRole('button', { name: /Apply palette to all/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Close popover' }));

    await waitFor(() => expect(onApply).toHaveBeenCalledTimes(1));
    expect(onApply.mock.calls[0][2]).toMatchObject({
      palette: 'default',
      colors: undefined,
      colorsByKey: undefined,
    });

    await act(async () => applied.resolve({ palette: 'default' }));
    await waitFor(() => expect(onSaved).toHaveBeenLastCalledWith({ palette: 'default' }));
    expect(screen.getByTestId('draft-style')).not.toHaveTextContent('#999999');

    // The old debounce and the close handler must not resurrect colour overrides.
    await act(() => new Promise((resolve) => window.setTimeout(resolve, 550)));
    expect(mocks.updateChartStyle).not.toHaveBeenCalled();
  });

  it('serializes the bulk write after an in-flight save and ignores stale final state', async () => {
    const saving = deferred<ReturnType<typeof response>>();
    const applied = deferred<ChartStyleConfig>();
    mocks.updateChartStyle.mockReturnValue(saving.promise);
    const onApply = vi.fn(() => applied.promise);
    const onSaved = renderPopover(onApply);

    fireEvent.click(screen.getByRole('button', { name: 'Edit draft' }));
    await waitFor(
      () => expect(mocks.updateChartStyle).toHaveBeenCalledTimes(1),
      { timeout: 1_500 },
    );

    fireEvent.click(screen.getByRole('button', { name: /Apply palette to all/ }));
    expect(onApply).not.toHaveBeenCalled();

    await act(async () => saving.resolve(response({ palette: 'default', colors: ['#999999'] })));
    await waitFor(() => expect(onApply).toHaveBeenCalledTimes(1));
    await act(async () => applied.resolve({ palette: 'default' }));

    await waitFor(() => expect(onSaved).toHaveBeenLastCalledWith({ palette: 'default' }));
    expect(screen.getByTestId('draft-style')).not.toHaveTextContent('#999999');
    await act(() => new Promise((resolve) => window.setTimeout(resolve, 550)));
    expect(mocks.updateChartStyle).toHaveBeenCalledTimes(1);
  });
});
