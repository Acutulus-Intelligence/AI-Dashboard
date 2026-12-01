import { describe, expect, it } from 'vitest';
import type { LayoutItem } from 'react-grid-layout/legacy';
import {
  DASHBOARD_COLS,
  dashboardColsForWidth,
  layoutForCols,
} from '../src/features/sections/dashboardGridLayout';

function layout(): LayoutItem[] {
  return [
    { i: 'half-left', x: 0, y: 0, w: 6, h: 6, minW: 2, minH: 2 },
    { i: 'half-right', x: 6, y: 0, w: 6, h: 6, minW: 2, minH: 2 },
    { i: 'wide', x: 0, y: 6, w: 12, h: 3, minW: 2, minH: 2 },
    { i: 'text', x: 0, y: 9, w: 3, h: 1, minW: 1, minH: 1 },
  ];
}

function summary(items: LayoutItem[]) {
  return items.map(({ i, x, y, w, minW }) => ({ i, x, y, w, minW }));
}

describe('dashboardColsForWidth', () => {
  it('keeps the full 12-column grid on wide containers', () => {
    expect(dashboardColsForWidth(1200)).toBe(DASHBOARD_COLS);
    expect(dashboardColsForWidth(900)).toBe(DASHBOARD_COLS);
  });

  it('uses two columns on tablet-sized containers', () => {
    expect(dashboardColsForWidth(899)).toBe(2);
    expect(dashboardColsForWidth(600)).toBe(2);
  });

  it('uses a single column on phone-sized containers', () => {
    expect(dashboardColsForWidth(599)).toBe(1);
    expect(dashboardColsForWidth(390)).toBe(1);
  });
});

describe('layoutForCols', () => {
  it('leaves the persisted layout untouched at the full column count', () => {
    const persisted = layout();
    expect(layoutForCols(persisted, DASHBOARD_COLS)).toBe(persisted);
  });

  it('stacks every widget full width in one column', () => {
    expect(summary(layoutForCols(layout(), 1))).toEqual([
      { i: 'half-left', x: 0, y: 0, w: 1, minW: 1 },
      { i: 'half-right', x: 0, y: 6, w: 1, minW: 1 },
      { i: 'wide', x: 0, y: 12, w: 1, minW: 1 },
      { i: 'text', x: 0, y: 15, w: 1, minW: 1 },
    ]);
  });

  it('pairs half-width widgets and expands wide ones in two columns', () => {
    expect(summary(layoutForCols(layout(), 2))).toEqual([
      { i: 'half-left', x: 0, y: 0, w: 1, minW: 1 },
      { i: 'half-right', x: 1, y: 0, w: 1, minW: 1 },
      { i: 'wide', x: 0, y: 6, w: 2, minW: 2 },
      { i: 'text', x: 0, y: 9, w: 1, minW: 1 },
    ]);
  });

  it('keeps every item inside the narrow grid bounds', () => {
    for (const cols of [1, 2]) {
      for (const item of layoutForCols(layout(), cols)) {
        expect(item.x).toBeGreaterThanOrEqual(0);
        expect(item.w).toBeGreaterThanOrEqual(1);
        expect(item.x + item.w).toBeLessThanOrEqual(cols);
        expect(item.minW).toBeLessThanOrEqual(item.w);
      }
    }
  });

  it('preserves reading order when re-packing', () => {
    const ordered = layout();
    expect(layoutForCols(ordered, 1).map((item) => item.i)).toEqual(ordered.map((item) => item.i));
    expect(layoutForCols(ordered, 2).map((item) => item.i)).toEqual(ordered.map((item) => item.i));
  });
});
