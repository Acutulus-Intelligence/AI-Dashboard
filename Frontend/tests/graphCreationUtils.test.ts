import { describe, expect, it } from 'vitest';
import type { ChartConfigResponse } from '../src/services/graphsApi';
import {
  buildSaveChartRequest,
  configEqual,
  histogramSwitchBlocked,
  topNChangedSinceSave,
} from '../src/features/pages/graphCreationUtils';

function result(overrides: Partial<ChartConfigResponse> = {}): ChartConfigResponse {
  return {
    title: 'Raw values',
    chartType: 'bar',
    xAxis: 'value',
    yAxis: ['value'],
    aggregation: 'none',
    groupBy: null,
    sqlQuery: 'SELECT value FROM measurements',
    queryResult: [{ value: 1 }, { value: 2 }],
    styleConfig: {},
    dataModel: { filters: [], groupBy: [], aggregations: [], orderBy: [] },
    ...overrides,
  };
}

describe('configEqual', () => {
  it('detects a data-model-only refinement', () => {
    const saved = result();
    const refined = result({
      dataModel: {
        filters: [{ column: 'value', operator: '>', value: '1' }],
        groupBy: [],
        aggregations: [],
        orderBy: [],
      },
    });

    expect(configEqual(refined, saved)).toBe(false);
    expect(configEqual(result(), saved)).toBe(true);
  });
});

describe('buildSaveChartRequest', () => {
  it('keeps the collection dataset and data model on save-as-new', () => {
    const dataModel = {
      filters: [{ column: 'value', operator: '>', value: '1' }],
      groupBy: ['category'],
      aggregations: [{ column: 'value', function: 'sum' }],
      orderBy: [],
    };
    const request = buildSaveChartRequest({
      title: 'Copy',
      result: result({ dataModel }),
      styleConfig: { palette: 'ocean' },
      sourceType: 'collection',
      connectionId: '',
      tableName: '',
      fileId: 'file-current',
      folderId: 'folder-1',
    });

    expect(request).toMatchObject({
      datasetId: 'file-current',
      dataModel,
      connectionId: null,
      tableName: null,
      folderId: 'folder-1',
    });
  });
});

describe('topNChangedSinceSave', () => {
  it('uses the saved snapshot after local switching mutates the preview style', () => {
    const preview = result({ styleConfig: { params: { topN: 10 } } });

    expect(
      topNChangedSinceSave(
        { params: { topN: 10 } },
        { params: { topN: 5 } },
        result({ styleConfig: { params: { topN: 5 } } }),
        preview,
      ),
    ).toBe(true);
  });

  it('detects an increase before the first save', () => {
    expect(
      topNChangedSinceSave(
        { params: { topN: 12 } },
        null,
        null,
        result({ styleConfig: { params: { topN: 5 } } }),
      ),
    ).toBe(true);
  });

  it('does not refresh when Top-N matches the saved snapshot', () => {
    expect(
      topNChangedSinceSave(
        { params: { topN: 5 } },
        { params: { topN: 5 } },
        result({ styleConfig: { params: { topN: 5 } } }),
        result({ styleConfig: {} }),
      ),
    ).toBe(false);
  });
});

describe('histogramSwitchBlocked', () => {
  it('allows a raw, ungrouped result without Top-N', () => {
    expect(histogramSwitchBlocked(result(), {})).toBe(false);
  });

  it.each(['sum', 'count', 'avg', 'min', 'max'])('blocks %s aggregation', (aggregation) => {
    expect(histogramSwitchBlocked(result({ aggregation }), {})).toBe(true);
  });

  it('blocks a configured group-by dimension', () => {
    expect(histogramSwitchBlocked(result({ groupBy: 'category' }), {})).toBe(true);
  });

  it('blocks data-model aggregations and grouping independently', () => {
    expect(
      histogramSwitchBlocked(
        result({
          dataModel: {
            filters: [],
            groupBy: [],
            aggregations: [{ column: 'value', function: 'sum' }],
            orderBy: [],
          },
        }),
        {},
      ),
    ).toBe(true);
    expect(
      histogramSwitchBlocked(
        result({
          dataModel: { filters: [], groupBy: ['category'], aggregations: [], orderBy: [] },
        }),
        {},
      ),
    ).toBe(true);
  });

  it('blocks obvious SQL GROUP BY even without aggregation metadata', () => {
    expect(
      histogramSwitchBlocked(
        result({ sqlQuery: 'SELECT category, value FROM t\nGROUP BY category, value' }),
        {},
      ),
    ).toBe(true);
  });

  it('blocks active and still-server-shaped Top-N results', () => {
    expect(histogramSwitchBlocked(result(), { params: { topN: 5 } })).toBe(true);
    expect(
      histogramSwitchBlocked(result({ styleConfig: { params: { topN: 5 } } }), {}),
    ).toBe(true);
  });
});
