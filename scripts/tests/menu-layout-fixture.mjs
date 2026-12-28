import { layoutCases } from '../summarize-menu-load.mjs';

export function menuLayouts() {
  return layoutCases
    .map(([Width, TextScale]) => ({ Width, TextScale, Compact: Width < 600 || Width === 680 && TextScale === 2,
      Caption: Width >= 940, Gap: 12 }));
}
