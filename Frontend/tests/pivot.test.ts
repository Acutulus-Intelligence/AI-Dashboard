import { describe, expect, it, vi } from 'vitest';
import { orderPivotRows, pivotTotal } from '../src/features/charts/pivot';

describe('pivotTotal', () => {
  it.each(['sum', 'count'])('%s adds cell values and ignores gaps', (aggregation) => {
    expect(pivotTotal([2, null, 3, 4], aggregation)).toBe(9);
  });

  it('uses the minimum for MIN and maximum for MAX instead of summing', () => {
    expect(pivotTotal([8, 2, 5], 'min')).toBe(2);
    expect(pivotTotal([8, 2, 5], 'max')).toBe(8);
  });

  it('hides AVG totals when source counts are unavailable', () => {
    expect(pivotTotal([10, 20], 'avg')).toBeNull();
    expect(pivotTotal([10, 20], 'avg', [1])).toBeNull();
    expect(pivotTotal([10, 20], 'avg', [1, null])).toBeNull();
  });

  it('uses source counts for a weighted AVG when they are available', () => {
    expect(pivotTotal([10, 20], 'avg', [1, 3])).toBe(17.5);
  });
});

describe('orderPivotRows', () => {
  const rows = [
    { id: 'wide-range', values: [1, 9] },
    { id: 'small-values', values: [2, 3] },
  ];

  it('sorts MIN rows by their actual minimum total', () => {
    const ordered = orderPivotRows(rows, 'min', true, (row) => pivotTotal(row.values, 'min'));
    expect(ordered.map((row) => row.id)).toEqual(['small-values', 'wide-range']);
  });

  it('does not sort AVG rows by a misleading total', () => {
    const getTotal = vi.fn(() => null);
    const ordered = orderPivotRows(rows, 'avg', true, getTotal);

    expect(ordered).toBe(rows);
    expect(getTotal).not.toHaveBeenCalled();
  });
});
