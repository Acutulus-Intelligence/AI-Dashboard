import { describe, expect, it } from 'vitest';
import { funnelMargins } from '../src/features/charts/descriptors/funnel';

describe('funnel chart margins', () => {
  it.each([true, false])(
    'keeps left and right margins equal when labels are %s',
    (labels) => {
      for (const longest of [0, 5, 18, 26, 60]) {
        const margin = funnelMargins(labels, longest);
        expect(margin.left).toBe(margin.right);
      }
    },
  );

  it('reserves label space on both sides when stage labels are shown', () => {
    const margin = funnelMargins(true, 18);
    expect(margin.left).toBeGreaterThanOrEqual(24);
    expect(margin.right).toBeGreaterThanOrEqual(24);
    expect(margin.left).toBe(margin.right);
  });

  it('grows with longer labels and stays large enough (capped) for very long ones', () => {
    const short = funnelMargins(true, 4).right;
    const long = funnelMargins(true, 60).right;

    expect(long).toBeGreaterThan(short);
    expect(long).toBe(140);
    expect(funnelMargins(true, 60).left).toBe(long);
  });

  it('uses a small symmetric margin when labels are off', () => {
    const margin = funnelMargins(false, 60);
    expect(margin.left).toBe(8);
    expect(margin.right).toBe(8);
  });
});
