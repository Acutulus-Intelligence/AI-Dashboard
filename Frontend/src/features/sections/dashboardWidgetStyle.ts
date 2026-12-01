import type { ChartStyleConfig } from '../charts/types';

/** Keeps duplicate placements of the same saved chart on one canonical style. */
export function updateMatchingChartStyle<T extends { kind: string; savedChartId?: string }>(
  widgets: T[],
  savedChartId: string,
  style: ChartStyleConfig | null,
): T[] {
  return widgets.map((widget) =>
    widget.kind === 'chart' && widget.savedChartId === savedChartId
      ? Object.assign({}, widget, { styleConfig: style ?? undefined })
      : widget,
  );
}
