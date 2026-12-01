import process from 'node:process';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { formatTimeLabel, formatTimeTick } from '../src/features/charts/axis';
import { transformResult } from '../src/features/charts/transform';
import type { ChartConfigResponse } from '../src/lib/api/charts';

const originalTimeZone = process.env.TZ;
const DAY_MS = 24 * 60 * 60 * 1000;

function dateResult(values: string[]): ChartConfigResponse {
  return {
    title: 'Dates',
    chartType: 'line',
    xAxis: 'day',
    yAxis: ['value'],
    aggregation: 'sum',
    groupBy: null,
    sqlQuery: 'SELECT day, value FROM t',
    queryResult: values.map((day, index) => ({ day, value: index + 1 })),
  };
}

describe('calendar date parsing in a negative UTC offset', () => {
  beforeEach(() => {
    process.env.TZ = 'America/New_York';
  });

  afterEach(() => {
    if (originalTimeZone === undefined) delete process.env.TZ;
    else process.env.TZ = originalTimeZone;
  });

  it('keeps YYYY-MM-DD on the same local calendar day', () => {
    const data = transformResult(dateResult(['2024-01-01', '2024-01-04']));
    const timestamp = data.xTime?.[0];

    expect(timestamp).toBe(new Date(2024, 0, 1).getTime());
    expect(new Date(timestamp ?? 0).getDate()).toBe(1);
    expect(formatTimeTick(timestamp ?? 0, 3 * DAY_MS)).toBe(
      new Date(2024, 0, 1).toLocaleDateString(undefined, { month: 'short', day: 'numeric' }),
    );
    expect(formatTimeLabel(timestamp ?? 0, 3 * DAY_MS)).toBe(
      new Date(2024, 0, 1).toLocaleDateString(undefined, {
        year: 'numeric',
        month: 'short',
        day: 'numeric',
      }),
    );
  });

  it('retains instant semantics for timezone-bearing timestamps', () => {
    const instant = '2024-01-01T00:00:00Z';
    const data = transformResult(dateResult([instant, '2024-01-04T00:00:00Z']));

    expect(data.xTime?.[0]).toBe(Date.parse(instant));
    // New York is still on December 31 at this instant.
    expect(new Date(data.xTime?.[0] ?? 0).getDate()).toBe(31);
  });
});
