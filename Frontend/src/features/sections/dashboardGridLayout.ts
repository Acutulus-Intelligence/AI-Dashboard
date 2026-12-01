import type { LayoutItem } from 'react-grid-layout/legacy';

/** Persisted dashboard layouts always use this many columns. */
export const DASHBOARD_COLS = 12;

/** Containers at least this wide keep the full 12-column grid. */
const FULL_GRID_MIN_WIDTH = 900;

/** Mid-size containers (tablets) collapse to two columns. */
const TABLET_GRID_MIN_WIDTH = 600;

const TABLET_COLS = 2;
const MOBILE_COLS = 1;

export function dashboardColsForWidth(width: number): number {
  if (width >= FULL_GRID_MIN_WIDTH) return DASHBOARD_COLS;
  if (width >= TABLET_GRID_MIN_WIDTH) return TABLET_COLS;
  return MOBILE_COLS;
}

/**
 * Projects a persisted 12-column layout onto a narrower grid.
 *
 * Coordinates are only meaningful for the column count used to save them, so a
 * smaller grid re-packs widgets in reading order instead of reusing x/w units
 * that would overflow the new bounds. Layout changes from a narrow grid are not
 * persisted; the canonical 12-column layout remains the source of truth.
 */
export function layoutForCols(layout: LayoutItem[], cols: number): LayoutItem[] {
  if (cols === DASHBOARD_COLS) return layout;

  const ordered = [...layout].sort((a, b) => a.y - b.y || a.x - b.x);
  const packed: LayoutItem[] = [];
  let x = 0;
  let y = 0;
  let shelfHeight = 0;

  for (const item of ordered) {
    const w = Math.min(cols, Math.max(1, Math.ceil((item.w * cols) / DASHBOARD_COLS)));

    if (x + w > cols) {
      y += shelfHeight;
      x = 0;
      shelfHeight = 0;
    }

    packed.push({
      ...item,
      x,
      y,
      w,
      minW: Math.max(1, Math.min(item.minW ?? 1, w)),
    });

    x += w;
    shelfHeight = Math.max(shelfHeight, item.h);
  }

  return packed;
}
