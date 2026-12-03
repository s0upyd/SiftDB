/**
 * Splitter positions kept between runs (the schema tree's width, the editor's height, the mini-map's width). Each is
 * stored as the size the user chose, in CSS pixels, in this viewer's localStorage. What is drawn is that size fitted to
 * the room there is now, so a size chosen on a big screen, or a window made smaller, never leaves a pane squeezed out:
 * it comes back to the chosen size when there is room again. A stored value that is not a sensible number (blocked
 * storage, an old or hand-edited value) gives the default.
 */
export function loadSize(key: string, fallback: number): number {
  try {
    const v = Number(localStorage.getItem(key));
    return Number.isFinite(v) && v >= 40 && v <= 10_000 ? v : fallback;
  } catch {
    return fallback; // private window or blocked storage
  }
}

export function saveSize(key: string, px: number) {
  try { localStorage.setItem(key, String(Math.round(px))); } catch { /* this run only */ }
}

/** `px` within [min, max]; when the room is smaller than the minimum, the minimum wins. */
export function fit(px: number, min: number, max: number): number {
  return Math.round(Math.max(min, Math.min(px, max)));
}
