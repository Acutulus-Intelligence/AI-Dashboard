export type PivotAggregation = 'sum' | 'count' | 'min' | 'max' | 'avg';

function normalizeAggregation(aggregation?: string | null): PivotAggregation {
  switch (aggregation?.trim().toLowerCase()) {
    case 'count':
      return 'count';
    case 'min':
      return 'min';
    case 'max':
      return 'max';
    case 'avg':
      return 'avg';
    default:
      return 'sum';
  }
}

/**
 * Aggregates pivot cells for a total. AVG is only meaningful with source-row
 * counts for each displayed average; SQL AVG results do not include those counts.
 */
export function pivotTotal(
  values: readonly (number | null)[],
  aggregation?: string | null,
  sourceCounts?: readonly (number | null)[],
): number | null {
  const kind = normalizeAggregation(aggregation);

  if (kind === 'avg') {
    if (!sourceCounts || sourceCounts.length !== values.length) return null;

    let weightedSum = 0;
    let count = 0;
    for (let index = 0; index < values.length; index += 1) {
      const value = values[index];
      if (value == null || !Number.isFinite(value)) continue;
      const sourceCount = sourceCounts[index];
      if (sourceCount == null || !Number.isFinite(sourceCount) || sourceCount <= 0) return null;
      weightedSum += value * sourceCount;
      count += sourceCount;
    }
    return count > 0 ? weightedSum / count : null;
  }

  const numbers = values.filter(
    (value): value is number => value != null && Number.isFinite(value),
  );
  if (numbers.length === 0) return null;

  switch (kind) {
    case 'min':
      return Math.min(...numbers);
    case 'max':
      return Math.max(...numbers);
    default:
      // SUM cells add together, and COUNT cells are counts to add together.
      return numbers.reduce((total, value) => total + value, 0);
  }
}

/** AVG rows stay in source order when their totals are unavailable/misleading. */
export function orderPivotRows<T>(
  rows: readonly T[],
  aggregation: string | null | undefined,
  sortByTotal: boolean,
  getTotal: (row: T) => number | null,
): readonly T[] {
  if (!sortByTotal || normalizeAggregation(aggregation) === 'avg') return rows;

  return [...rows].sort((a, b) => {
    const aTotal = getTotal(a);
    const bTotal = getTotal(b);
    if (aTotal == null) return bTotal == null ? 0 : 1;
    if (bTotal == null) return -1;
    return bTotal - aTotal;
  });
}
