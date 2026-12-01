import { describe, expect, it } from 'vitest';
import { buildExportTable } from '../src/features/charts/exportChartData';
import { heatmapLegendDomain } from '../src/features/charts/heatmap';
import { buildMatrix } from '../src/features/charts/matrix';
import { isSyntheticOtherCategory, shapeForTopN } from '../src/features/charts/shape';
import { transformResult } from '../src/features/charts/transform';
import type { ChartData } from '../src/features/charts/types';
import type { ChartConfigResponse } from '../src/lib/api/charts';
import { updateMatchingChartStyle } from '../src/features/sections/dashboardWidgetStyle';

const multiSeries: ChartData = {
  labels: ['A', 'B'],
  datasets: [
    { label: 'Displayed', values: [10, 20] },
    { label: 'Hidden', values: [100, 200] },
  ],
  xAxis: 'Category',
};

describe('single-series exports', () => {
  it.each(['kpi', 'gauge', 'funnel', 'treemap', 'pie', 'radial'])(
    '%s exports only the displayed first dataset',
    (chartId) => {
      const table = buildExportTable(multiSeries, chartId);
      expect(table.header).toEqual(['Category', 'Displayed']);
      expect(table.rows).toEqual([
        ['A', 10],
        ['B', 20],
      ]);
    },
  );

  it('keeps all datasets for a multi-series bar export', () => {
    expect(buildExportTable(multiSeries, 'bar').header).toEqual([
      'Category',
      'Displayed',
      'Hidden',
    ]);
  });
});

describe('heatmap legend domain', () => {
  it('uses the signed matrix maximum rather than the intensity maxAbs', () => {
    const data: ChartData = {
      labels: ['X', 'X'],
      datasets: [{ label: 'Value', values: [-10, -2] }],
      queryResult: [
        { Column: 'X', Row: 'R1', Value: -10 },
        { Column: 'X', Row: 'R2', Value: -2 },
      ],
      xAxis: 'Column',
      groupBy: 'Row',
      aggregation: 'sum',
    };
    const matrix = buildMatrix(data);

    expect(matrix).not.toBeNull();
    expect(matrix?.maxAbs).toBe(10);
    expect(matrix?.max).toBe(-2);
    expect(heatmapLegendDomain(matrix!)).toEqual({ min: -10, max: -2 });
  });
});

describe('synthetic Top-N Other', () => {
  it('marks only the client-generated Other category as non-filterable', () => {
    const raw: ChartData = {
      labels: ['A', 'B', 'C'],
      datasets: [{ label: 'Value', values: [3, 2, 1] }],
      aggregation: 'sum',
    };
    const shaped = shapeForTopN(raw, 2, 'sum');

    expect(shaped.labels).toEqual(['A', 'B', 'Other']);
    expect(isSyntheticOtherCategory(shaped, 'Other')).toBe(true);
    expect(isSyntheticOtherCategory(shaped, 'other')).toBe(true);
    expect(isSyntheticOtherCategory(shaped, 'A')).toBe(false);
    expect(isSyntheticOtherCategory(raw, 'Other')).toBe(false);
  });

  it('does not reshape server-shaped grouped rows or merge their series', () => {
    const response: ChartConfigResponse = {
      title: 'Grouped',
      chartType: 'bar',
      xAxis: 'category',
      yAxis: ['amount'],
      aggregation: 'sum',
      groupBy: 'series',
      sqlQuery: 'SELECT 1',
      styleConfig: { params: { topN: 1 } },
      queryResult: [
        { category: 'B', series: 'X', amount: 100 },
        { category: 'B', series: 'Y', amount: 1 },
        { category: 'Other', series: 'X', amount: 10 },
        { category: 'Other', series: 'Y', amount: 20 },
      ],
    };
    const transformed = transformResult(response);

    const shaped = shapeForTopN(transformed, 1, 'sum');

    expect(shaped).toBe(transformed);
    expect(shaped.labels).toEqual(['B', 'B', 'Other', 'Other']);
    expect(shaped.datasets[0].values).toEqual([100, 1, 10, 20]);
    expect(isSyntheticOtherCategory(shaped, 'Other')).toBe(true);
  });
});

describe('quick-style widget synchronization', () => {
  it('updates every placement of the saved chart and leaves other widgets alone', () => {
    const widgets = [
      { kind: 'chart', id: 'one', savedChartId: 'saved-1', styleConfig: { palette: 'old' } },
      { kind: 'chart', id: 'two', savedChartId: 'saved-1', styleConfig: { palette: 'old' } },
      { kind: 'chart', id: 'three', savedChartId: 'saved-2', styleConfig: { palette: 'old' } },
      { kind: 'text', id: 'text' },
    ];
    const next = updateMatchingChartStyle(widgets, 'saved-1', { palette: 'new' });

    expect(next[0].styleConfig).toEqual({ palette: 'new' });
    expect(next[1].styleConfig).toEqual({ palette: 'new' });
    expect(next[2].styleConfig).toEqual({ palette: 'old' });
    expect(next[3]).toBe(widgets[3]);
  });
});
