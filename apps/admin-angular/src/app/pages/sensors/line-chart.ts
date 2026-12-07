import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';

/** Un point : horodatage Unix (s) et valeur ; null = pas de mesure (trou dans la courbe, jamais un zéro). */
export type Point = readonly [number, number | null];

const W = 600, H = 150, PAD_L = 40, PAD_R = 8, PAD_T = 10, PAD_B = 22;

/**
 * Courbe d'une seule mesure sur 24 h : trait de 2 px, grille discrète, réticule + infobulle au survol (souris, toucher, clavier).
 * Une seule série : pas de légende, le titre la nomme. Les trous (capteur muet) coupent la courbe.
 */
@Component({
  selector: 'app-line-chart',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    :host { display: block; }
    figure { margin: 0; position: relative; }
    figcaption { display: flex; justify-content: space-between; align-items: baseline; gap: 8px; margin-bottom: 6px; }
    figcaption strong { font-size: 0.9rem; }
    figcaption span { color: var(--text-3); font-size: 0.8rem; }
    svg { width: 100%; height: auto; display: block; touch-action: pan-y; outline: none; }
    svg:focus-visible { box-shadow: 0 0 0 2px var(--accent); border-radius: 6px; }
    .grid { stroke: var(--line); stroke-width: 1; }
    .tick { fill: var(--text-3); font-size: 10px; font-variant-numeric: tabular-nums; }
    .line { fill: none; stroke: var(--accent); stroke-width: 2; stroke-linejoin: round; stroke-linecap: round; }
    .cross { stroke: var(--text-3); stroke-width: 1; stroke-dasharray: 3 3; }
    .dot { fill: var(--accent); stroke: var(--bg-1); stroke-width: 2; }
    .tip { position: absolute; top: 28px; transform: translateX(-50%); pointer-events: none; white-space: nowrap;
      background: var(--bg-3); border: 1px solid var(--line-strong); border-radius: 8px; padding: 4px 8px; font-size: 0.8rem; color: var(--text); }
    .tip b { font-variant-numeric: tabular-nums; }
    .empty { color: var(--text-3); font-size: 0.85rem; padding: 24px 0; text-align: center; }
  `,
  template: `
    <figure>
      <figcaption><strong>{{ label() }}</strong>@if (range(); as r) { <span>min {{ fmt(r.min) }} · max {{ fmt(r.max) }}</span> }</figcaption>
      @if (geo(); as g) {
        <svg [attr.viewBox]="'0 0 ' + W + ' ' + H" role="img" tabindex="0" [attr.aria-label]="label() + ' sur 24 heures. Flèches gauche et droite pour parcourir les valeurs.'"
             (pointermove)="hover($event)" (pointerleave)="active.set(null)" (keydown)="key($event)" (blur)="active.set(null)">
          @for (t of g.yTicks; track t.v) {
            <line class="grid" [attr.x1]="PAD_L" [attr.x2]="W - PAD_R" [attr.y1]="t.y" [attr.y2]="t.y" />
            <text class="tick" [attr.x]="PAD_L - 6" [attr.y]="t.y + 3" text-anchor="end">{{ t.label }}</text>
          }
          @for (t of g.xTicks; track t.x) { <text class="tick" [attr.x]="t.x" [attr.y]="H - 6" text-anchor="middle">{{ t.label }}</text> }
          @for (d of g.paths; track $index) { <path class="line" [attr.d]="d" /> }
          @if (activePoint(); as p) {
            <line class="cross" [attr.x1]="p.x" [attr.x2]="p.x" [attr.y1]="PAD_T" [attr.y2]="H - PAD_B" />
            <circle class="dot" [attr.cx]="p.x" [attr.cy]="p.y" r="4" />
          }
        </svg>
        @if (activePoint(); as p) { <div class="tip" [style.left.%]="p.x / W * 100" role="status"><b>{{ fmt(p.v) }}</b> · {{ p.time }}</div> }
      } @else { <p class="empty">Pas encore de mesure sur cette période.</p> }
    </figure>
  `,
})
export class LineChart {
  readonly label = input.required<string>();
  readonly unit = input('');
  readonly digits = input(1);
  readonly points = input<readonly Point[]>([]);

  protected readonly W = W; protected readonly H = H; protected readonly PAD_L = PAD_L; protected readonly PAD_R = PAD_R; protected readonly PAD_T = PAD_T; protected readonly PAD_B = PAD_B;
  protected readonly active = signal<number | null>(null);

  private readonly valid = computed(() => this.points().filter((p): p is [number, number] => p[1] != null && Number.isFinite(p[1])));
  protected readonly range = computed(() => {
    const v = this.valid().map(p => p[1]);
    return v.length ? { min: Math.min(...v), max: Math.max(...v) } : null;
  });

  protected readonly geo = computed(() => {
    const pts = this.points(), r = this.range();
    if (!r || pts.length < 2) return null;
    const t0 = pts[0]![0], t1 = pts.at(-1)![0];
    const span = Math.max(1, r.max - r.min), pad = span * 0.15;
    const lo = r.min - pad, hi = r.max + pad;
    const x = (t: number) => PAD_L + (t - t0) / Math.max(1, t1 - t0) * (W - PAD_L - PAD_R);
    const y = (v: number) => PAD_T + (hi - v) / (hi - lo) * (H - PAD_T - PAD_B);

    const paths: string[] = [];
    let d = '';
    for (const [t, v] of pts) {
      if (v == null) { if (d) paths.push(d); d = ''; continue; }
      d += `${d ? 'L' : 'M'}${x(t).toFixed(1)},${y(v).toFixed(1)}`;
    }
    if (d) paths.push(d);

    const yTicks = [0, 0.5, 1].map(f => { const v = lo + (hi - lo) * f; return { v, y: y(v), label: v.toFixed(this.digits() > 0 && span < 5 ? 1 : 0) }; });
    const xTicks: { x: number; label: string }[] = [];
    const firstHour = Math.ceil(t0 / 3600) * 3600;
    for (let t = firstHour; t <= t1; t += 6 * 3600) xTicks.push({ x: x(t), label: this.hour(t) });
    return { x, y, paths, yTicks, xTicks };
  });

  protected readonly activePoint = computed(() => {
    const i = this.active(), g = this.geo(), pts = this.points();
    if (i == null || !g) return null;
    const p = pts[i];
    if (!p || p[1] == null) return null;
    return { x: g.x(p[0]), y: g.y(p[1]), v: p[1], time: this.time(p[0]) };
  });

  protected hover(e: PointerEvent): void {
    const svg = e.currentTarget as SVGSVGElement, box = svg.getBoundingClientRect(), g = this.geo(), pts = this.points();
    if (!g || !box.width) return;
    const sx = (e.clientX - box.left) / box.width * W;
    this.active.set(this.nearest(pts.findIndex(p => g.x(p[0]) >= sx)));
  }

  protected key(e: KeyboardEvent): void {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    e.preventDefault();
    const n = this.points().length, step = e.key === 'ArrowLeft' ? -1 : 1;
    let i = this.active() ?? (step < 0 ? n : -1);
    do { i += step; } while (i >= 0 && i < n && this.points()[i]![1] == null);
    if (i >= 0 && i < n) this.active.set(i);
  }

  /** L'indice mesuré le plus proche (le survol d'un trou montre la mesure voisine plutôt que rien). */
  private nearest(i: number): number | null {
    const pts = this.points();
    if (i < 0) i = pts.length - 1;
    for (let d = 0; d < pts.length; d++) {
      if (pts[i - d]?.[1] != null) return i - d;
      if (pts[i + d]?.[1] != null) return i + d;
    }
    return null;
  }

  protected fmt(v: number): string { return `${v.toLocaleString('fr-CA', { minimumFractionDigits: this.digits(), maximumFractionDigits: this.digits() })}${this.unit()}`; }
  private hour(t: number): string { return new Date(t * 1000).toLocaleTimeString('fr-CA', { hour: '2-digit', minute: '2-digit' }); }
  private time(t: number): string { return new Date(t * 1000).toLocaleString('fr-CA', { weekday: 'short', hour: '2-digit', minute: '2-digit' }); }
}
