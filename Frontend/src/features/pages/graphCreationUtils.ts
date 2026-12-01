import type { SaveChartRequest } from '../../lib/api/charts';
import type { ChartConfigResponse } from '../../services/graphsApi';
import type { ChartStyleConfig } from '../charts/types';

export type GraphSourceType = 'connection' | 'collection';

export function configEqual(a: ChartConfigResponse, b: ChartConfigResponse): boolean {
  return (
    a.chartType === b.chartType &&
    a.xAxis === b.xAxis &&
    JSON.stringify(a.yAxis) === JSON.stringify(b.yAxis) &&
    a.aggregation === b.aggregation &&
    a.groupBy === b.groupBy &&
    a.sqlQuery === b.sqlQuery &&
    JSON.stringify(a.dataModel ?? null) === JSON.stringify(b.dataModel ?? null)
  );
}

/** Top-N that affects how many result rows the server returns. */
export function topNOf(style?: ChartStyleConfig | null): number {
  const value = style?.params?.topN;
  return typeof value === 'number' && Number.isFinite(value) ? Math.trunc(value) : 0;
}

/**
 * Compare with the last persisted state, not the mutable preview result. Local
 * chart-type switching also updates result.styleConfig, so it is not a baseline.
 */
export function topNChangedSinceSave(
  currentStyle: ChartStyleConfig,
  savedStyleSnapshot: ChartStyleConfig | null,
  savedResultSnapshot: ChartConfigResponse | null,
  previewResult: ChartConfigResponse,
): boolean {
  const savedStyle =
    savedResultSnapshot?.styleConfig ?? savedStyleSnapshot ?? previewResult.styleConfig;
  return topNOf(currentStyle) !== topNOf(savedStyle);
}

/** Histograms need one row per observation; shaped rows cannot be ungrouped locally. */
export function histogramSwitchBlocked(
  result: ChartConfigResponse,
  styleConfig: ChartStyleConfig,
): boolean {
  const aggregation = result.aggregation?.trim().toLowerCase();
  if (aggregation && aggregation !== 'none') return true;
  if (result.groupBy?.trim()) return true;
  if ((result.dataModel?.aggregations.length ?? 0) > 0) return true;
  if ((result.dataModel?.groupBy.length ?? 0) > 0) return true;
  if (/\bgroup\s+by\b/i.test(result.sqlQuery)) return true;

  // Check both states: turning Top-N off locally does not restore rows that the
  // server already omitted until the chart is saved and executed again.
  return topNOf(styleConfig) > 0 || topNOf(result.styleConfig) > 0;
}

interface SaveChartInput {
  title: string;
  result: ChartConfigResponse;
  styleConfig: ChartStyleConfig;
  sourceType: GraphSourceType;
  connectionId: string;
  tableName: string;
  fileId: string;
  folderId: string | null;
}

/** Builds both first-save and save-as-new payloads so source metadata cannot drift. */
export function buildSaveChartRequest({
  title,
  result,
  styleConfig,
  sourceType,
  connectionId,
  tableName,
  fileId,
  folderId,
}: SaveChartInput): SaveChartRequest {
  return {
    title,
    chartType: result.chartType,
    xAxis: result.xAxis,
    yAxis: result.yAxis,
    aggregation: result.aggregation,
    groupBy: result.groupBy,
    sqlQuery: result.sqlQuery,
    connectionId: sourceType === 'connection' ? connectionId : null,
    tableName: sourceType === 'connection' ? tableName : null,
    datasetId: sourceType === 'collection' ? fileId : result.dataModel ? undefined : null,
    dataModel: result.dataModel ?? null,
    styleConfig,
    folderId,
  };
}
