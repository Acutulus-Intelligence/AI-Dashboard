import type { MatrixData } from './matrix';

/** Cell intensity uses absolute magnitude; the legend displays the signed range. */
export function heatmapLegendDomain(
  matrix: Pick<MatrixData, 'min' | 'max' | 'maxAbs'>,
): { min: number; max: number } {
  return { min: matrix.min, max: matrix.max };
}
