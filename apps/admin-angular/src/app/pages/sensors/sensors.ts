import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { interval } from 'rxjs';
import { problemMessage } from '../../core/problem';
import { Icon } from '../../shared/icon';
import { LineChart, type Point } from './line-chart';

/** Forme de /api/etat du Pi « homepi » (relayée par /api/admin/iot/etat, sans l'historique brut). Champs lus seulement. */
export interface PiSensor {
  nom: string; proprietaire?: string; etat: string; detail?: string;
  mesures: Record<string, number | null>; ok?: number; ko?: number; niveau?: string | null; mode?: string;
}
export interface PiState {
  appareil: string; version?: string; ip?: string; uptime_s?: number; maintenant?: number; simulation?: boolean;
  mqtt?: { connecte: boolean; hote?: string; racine?: string; erreur?: string };
  presence?: boolean;
  capteurs: PiSensor[];
  analyse?: {
    score?: number; verdict?: string; niveau?: string; visites?: number; mouvement?: string;
    sante?: Record<string, { pct_5min?: number; age_s?: number }>;
    diagnostic?: { id: string; niveau: string; titre: string; texte: string }[];
    jour?: { t_min?: number; t_max?: number; h_min?: number; h_max?: number };
    meteo?: { confort?: string; tendance_temp_c_h?: number; risque_condensation?: string };
  };
  evenements?: { type: string; horodatage: number; duree_s?: number; proche_cm?: number; visite?: number }[];
  /** Stations secondaires lues par l'API (ex. photorésistance) : une station muette est signalée sans masquer le reste. */
  stations?: { url: string; appareil?: string; ok: boolean; erreur?: string }[];
}
export interface PiSeries { colonnes: string[]; lignes: (number | null)[][] }
export interface PiLinks { tableau: string | null; grafana: string | null; courtier: string | null }

type Tone = 'ok' | 'warn' | 'bad' | 'muted' | 'info';
const TONE: Record<string, Tone> = { ok: 'ok', info: 'info', attention: 'warn', avertissement: 'warn', warn: 'warn', alerte: 'bad', erreur: 'bad', critique: 'bad', ko: 'bad' };
const SENSOR_LABEL: Record<string, string> = {
  dht11: 'DHT11 · température et humidité', hcsr04: 'HC-SR04 · distance', photoresistance: 'Photorésistance · luminosité',
};
/** Libellé, unité et décimales d'une mesure d'un capteur sans tuiles dédiées ; une mesure inconnue garde son nom brut. */
const MEASURE: Record<string, { label: string; unit: string; digits: number }> = {
  luminosite_pct: { label: 'Luminosité', unit: ' %', digits: 0 },
  tension_v: { label: 'Tension', unit: ' V', digits: 2 },
};
const KNOWN = new Set(['dht11', 'hcsr04']);

/**
 * Capteurs de la maison : le Raspberry Pi « homepi » (DHT11, HC-SR04) lu par l'API. Valeurs relues toutes les 3 s, courbes des
 * 24 dernières heures chaque minute. Le tableau du Pi et Grafana restent accessibles en liens.
 */
@Component({
  selector: 'app-sensors',
  imports: [MatProgressBarModule, Icon, LineChart],
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    .loading { height: 3px; }
    .head-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
    .head-actions a { display: inline-flex; align-items: center; gap: 6px; text-decoration: none; }
    .head-actions app-icon { --icon-size: 14px; }
    .checked { color: var(--text-3); font-size: 0.8rem; }
    .tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(160px, 1fr)); gap: 12px; margin: 0 0 16px; }
    .tile { padding: 14px 16px; }
    .tile small { display: block; color: var(--text-2); font-size: 0.8rem; }
    .tile .v { display: block; font-size: 1.7rem; font-weight: 700; font-variant-numeric: tabular-nums; margin: 4px 0 2px; color: var(--text); }
    .tile .s { color: var(--text-3); font-size: 0.78rem; }
    .tile .owner { display: block; margin-top: 6px; color: var(--text-2); font-size: 0.78rem; }
    .charts { display: grid; grid-template-columns: repeat(auto-fit, minmax(300px, 1fr)); gap: 12px; margin: 0 0 16px; }
    .charts .panel { padding: 14px 16px; }
    .cols { display: grid; grid-template-columns: repeat(auto-fit, minmax(300px, 1fr)); gap: 12px; }
    .cols .panel { padding: 14px 16px; }
    h2 { font-size: 1rem; margin: 0 0 10px; }
    ul.plain { list-style: none; margin: 0; padding: 0; display: grid; gap: 10px; }
    ul.plain li { display: grid; gap: 2px; }
    ul.plain .t { display: flex; align-items: center; gap: 8px; font-weight: 600; }
    ul.plain p { margin: 0; color: var(--text-2); font-size: 0.85rem; }
    .sensor { display: flex; justify-content: space-between; gap: 8px; align-items: center; }
    .muted { color: var(--text-3); font-size: 0.8rem; }
    table.data { width: 100%; border-collapse: collapse; font-size: 0.85rem; font-variant-numeric: tabular-nums; }
    table.data th, table.data td { text-align: right; padding: 4px 8px; border-bottom: 1px solid var(--line); }
    table.data th:first-child, table.data td:first-child { text-align: left; }
    details { margin-top: 12px; }
    summary { cursor: pointer; color: var(--text-2); font-size: 0.85rem; }
    .err { margin: 0 0 16px; }
  `,
  template: `
    <div class="page">
      <div class="page-head">
        <div><p class="eyebrow">Maison</p><h1>Capteurs</h1>
          <p>Station {{ state()?.appareil ?? 'homepi' }} (Raspberry Pi) : DHT11 et HC-SR04, relue toutes les 3 secondes par l'API.</p></div>
        <div class="head-actions">
          @if (checked(); as at) { <span class="checked">Mesuré à {{ at }}</span> }
          @if (links()?.tableau; as u) { <a class="btn" [href]="u" target="_blank" rel="noopener noreferrer"><app-icon name="external" />Tableau du Pi</a> }
          @if (links()?.grafana; as u) { <a class="btn" [href]="u" target="_blank" rel="noopener noreferrer"><app-icon name="activity" />Grafana</a> }
        </div>
      </div>
      <div class="loading">@if (loading()) { <mat-progress-bar mode="indeterminate" aria-label="Lecture des capteurs" /> }</div>

      @if (error(); as e) { <p class="err chip" data-tone="bad" role="alert">{{ e }}</p> }
      @for (st of downStations(); track st.url) { <p class="err chip" data-tone="warn" role="status">Station {{ st.url }} : {{ st.erreur }}</p> }

      @if (state(); as s) {
        <div class="tiles" role="list" aria-label="Valeurs actuelles">
          @if (dht(); as d) {
            <div class="panel tile" role="listitem"><small>Température</small><span class="v">{{ num(d.mesures['temperature_c'], ' °C') }}</span>
              <span class="s">@if (s.analyse?.jour; as j) { min {{ num(j.t_min, '°') }} · max {{ num(j.t_max, '°') }} aujourd'hui }</span>
              @if (d.proprietaire) { <span class="owner">{{ owners(d.proprietaire) }}</span> }</div>
            <div class="panel tile" role="listitem"><small>Humidité</small><span class="v">{{ num(d.mesures['humidite_pct'], ' %', 0) }}</span>
              <span class="s">@if (s.analyse?.jour; as j) { min {{ num(j.h_min, ' %', 0) }} · max {{ num(j.h_max, ' %', 0) }} }</span>
              @if (d.proprietaire) { <span class="owner">{{ owners(d.proprietaire) }}</span> }</div>
            <div class="panel tile" role="listitem"><small>Point de rosée</small><span class="v">{{ num(d.mesures['point_rosee_c'], ' °C') }}</span>
              <span class="s">condensation : {{ s.analyse?.meteo?.risque_condensation ?? '—' }}</span>
              @if (d.proprietaire) { <span class="owner">{{ owners(d.proprietaire) }}</span> }</div>
            <div class="panel tile" role="listitem"><small>Humidex</small><span class="v">{{ num(d.mesures['humidex'], '') }}</span>
              <span class="s">{{ s.analyse?.meteo?.confort ?? '' }}</span>
              @if (d.proprietaire) { <span class="owner">{{ owners(d.proprietaire) }}</span> }</div>
          }
          @if (sonar(); as h) {
            <div class="panel tile" role="listitem"><small>Distance</small><span class="v">{{ num(h.mesures['distance_cm'], ' cm') }}</span>
              <span class="s">{{ s.analyse?.mouvement ?? '' }}</span>
              @if (h.proprietaire) { <span class="owner">{{ owners(h.proprietaire) }}</span> }</div>
          }
          @for (c of others(); track c.nom) {
            @for (m of measures(c); track m.key) {
              <div class="panel tile" role="listitem"><small>{{ m.label }}</small><span class="v">{{ m.text ?? num(m.value, m.unit, m.digits) }}</span>
                <span class="s">{{ c.etat === 'ok' ? (c.niveau ?? sensorLabel(c.nom)) : 'capteur en défaut' }}</span>
                @if (c.proprietaire) { <span class="owner">{{ owners(c.proprietaire) }}</span> }</div>
            }
          }
          <div class="panel tile" role="listitem"><small>Présence</small><span class="v">{{ s.presence ? 'Oui' : 'Non' }}</span>
            <span class="s">{{ s.analyse?.visites ?? 0 }} visite(s) aujourd'hui</span></div>
          @if (s.analyse?.score != null) {
            <div class="panel tile" role="listitem"><small>Santé de la station</small><span class="v">{{ s.analyse!.score }}/100</span>
              <span class="chip" [attr.data-tone]="tone(s.analyse!.niveau)">{{ s.analyse!.verdict }}</span></div>
          }
        </div>
      }

      <div class="charts">
        <div class="panel"><app-line-chart label="Température" unit=" °C" [points]="series()['temperature_c'] ?? []" /></div>
        <div class="panel"><app-line-chart label="Humidité" unit=" %" [digits]="0" [points]="series()['humidite_pct'] ?? []" /></div>
        <div class="panel"><app-line-chart label="Distance (HC-SR04)" unit=" cm" [points]="series()['distance_cm'] ?? []" /></div>
        @if (hasLight()) { <div class="panel"><app-line-chart label="Luminosité (photorésistance)" unit=" %" [digits]="0" [points]="series()['luminosite_pct'] ?? []" /></div> }
      </div>

      @if (state(); as s) {
        <div class="cols">
          <section class="panel" aria-labelledby="h-sensors">
            <h2 id="h-sensors">Capteurs et liaison</h2>
            <ul class="plain">
              @for (c of s.capteurs; track c.nom) {
                <li><div class="sensor"><span class="t">{{ sensorLabel(c.nom) }}</span>
                  <span class="chip" [attr.data-tone]="c.etat === 'ok' ? 'ok' : 'bad'">{{ c.etat === 'ok' ? 'OK' : 'En défaut' }}</span></div>
                  <p>{{ c.proprietaire ? owners(c.proprietaire) + ' · ' : '' }}{{ health(c.nom) }}{{ c.detail ? ' · ' + c.detail : '' }}</p></li>
              }
              <li><div class="sensor"><span class="t">MQTT {{ s.mqtt?.hote ? '(' + s.mqtt!.hote + ')' : '' }}</span>
                <span class="chip" [attr.data-tone]="s.mqtt?.connecte ? 'ok' : 'bad'">{{ s.mqtt?.connecte ? 'Connecté' : 'Déconnecté' }}</span></div>
                <p>{{ s.mqtt?.racine ?? '' }}{{ s.mqtt?.erreur ? ' · ' + s.mqtt!.erreur : '' }}@if (links()?.courtier; as b) { · {{ b }} }</p></li>
            </ul>
            @if (s.uptime_s) { <p class="muted">En marche depuis {{ uptime(s.uptime_s) }} · version {{ s.version }}{{ s.simulation ? ' · simulation' : '' }}</p> }
          </section>

          <section class="panel" aria-labelledby="h-diag">
            <h2 id="h-diag">Diagnostic</h2>
            <ul class="plain">
              @for (d of s.analyse?.diagnostic ?? []; track d.id) {
                <li><span class="t"><span class="chip" [attr.data-tone]="tone(d.niveau)">{{ d.niveau }}</span>{{ d.titre }}</span><p>{{ d.texte }}</p></li>
              } @empty { <li class="muted">Rien à signaler.</li> }
            </ul>
          </section>

          <section class="panel" aria-labelledby="h-events">
            <h2 id="h-events">Passages devant le capteur</h2>
            <ul class="plain">
              @for (e of visits(); track e.horodatage) {
                <li><span class="t">{{ when(e.horodatage) }}</span>
                  <p>{{ e.duree_s != null ? num(e.duree_s, ' s') + ' de présence' : 'présence' }}{{ e.proche_cm != null ? ', au plus près ' + num(e.proche_cm, ' cm') : '' }}</p></li>
              } @empty { <li class="muted">Aucun passage récent.</li> }
            </ul>
          </section>
        </div>

        <details>
          <summary>Voir les données de la dernière heure (tableau)</summary>
          <div class="scroll-x">
            <table class="data">
              <thead><tr><th>Heure</th><th>Température (°C)</th><th>Humidité (%)</th><th>Distance (cm)</th><th>Présence</th></tr></thead>
              <tbody>
                @for (r of lastHour(); track r.t) {
                  <tr><td>{{ clock(r.t) }}</td><td>{{ num(r.temp, '') }}</td><td>{{ num(r.hum, '', 0) }}</td><td>{{ num(r.dist, '') }}</td><td>{{ r.pres ? 'oui' : 'non' }}</td></tr>
                }
              </tbody>
            </table>
          </div>
        </details>
      }
    </div>
  `,
})
export class Sensors {
  private readonly http = inject(HttpClient);

  protected readonly state = signal<PiState | null>(null);
  protected readonly raw = signal<PiSeries | null>(null);
  protected readonly links = signal<PiLinks | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  private readonly readAt = signal<Date | null>(null);

  protected readonly dht = computed(() => this.state()?.capteurs.find(c => c.nom === 'dht11') ?? null);
  protected readonly sonar = computed(() => this.state()?.capteurs.find(c => c.nom === 'hcsr04') ?? null);
  protected readonly others = computed(() => (this.state()?.capteurs ?? []).filter(c => !KNOWN.has(c.nom)));
  protected readonly downStations = computed(() => (this.state()?.stations ?? []).filter(st => !st.ok));
  protected readonly hasLight = computed(() => (this.series()['luminosite_pct'] ?? []).some(p => p[1] != null));
  protected readonly visits = computed(() => (this.state()?.evenements ?? []).filter(e => e.type === 'absence').slice(0, 6));
  protected readonly checked = computed(() => this.readAt()?.toLocaleTimeString('fr-CA', { hour: '2-digit', minute: '2-digit', second: '2-digit' }) ?? null);

  /** Une série par colonne : [horodatage, valeur]. */
  protected readonly series = computed<Record<string, Point[]>>(() => {
    const s = this.raw();
    if (!s) return {};
    const ts = s.colonnes.indexOf('ts');
    const out: Record<string, Point[]> = {};
    s.colonnes.forEach((name, i) => { if (i !== ts) out[name] = s.lignes.map(l => [l[ts] as number, l[i] ?? null] as const); });
    return out;
  });

  protected readonly lastHour = computed(() => {
    const s = this.raw();
    if (!s) return [];
    const c = (n: string) => s.colonnes.indexOf(n);
    return s.lignes.slice(-60).reverse().map(l => ({
      t: l[c('ts')] as number, temp: l[c('temperature_c')] ?? null, hum: l[c('humidite_pct')] ?? null, dist: l[c('distance_cm')] ?? null, pres: !!l[c('presence')],
    }));
  });

  constructor() {
    const destroy = inject(DestroyRef);
    this.http.get<PiLinks>('/api/admin/iot/liens').subscribe({ next: l => this.links.set(l), error: () => {} });
    this.loadState();
    this.loadSeries();
    interval(3_000).pipe(takeUntilDestroyed(destroy)).subscribe(() => this.loadState());
    interval(60_000).pipe(takeUntilDestroyed(destroy)).subscribe(() => this.loadSeries());
  }

  protected loadState(): void {
    this.http.get<PiState>('/api/admin/iot/etat').subscribe({
      next: s => { this.state.set(s); this.readAt.set(new Date()); this.error.set(null); this.loading.set(false); },
      error: e => { this.error.set(problemMessage(e, 'La station de capteurs ne répond pas.')); this.loading.set(false); },
    });
  }

  private loadSeries(): void {
    this.http.get<PiSeries>('/api/admin/iot/serie').subscribe({ next: s => this.raw.set(s), error: () => {} });
  }

  /** « Responsable : Alexi », ou « Responsables : Alexi et Maxence » quand plusieurs personnes partagent le capteur. */
  protected owners(who: string | null | undefined): string {
    const many = !!who && /,| et | & /.test(who);
    return `${many ? 'Responsables' : 'Responsable'} : ${who ?? ''}`;
  }

  protected measures(c: PiSensor) {
    // Photorésistance branchée sans convertisseur (mode gpio) : seulement clair ou sombre, pas de pourcentage à afficher.
    const binary = c.mode === 'gpio' && !!c.niveau;
    return Object.entries(c.mesures ?? {}).map(([key, value]) => ({
      key, value, ...(MEASURE[key] ?? { label: key, unit: '', digits: 1 }),
      text: binary && key === 'luminosite_pct' ? c.niveau!.charAt(0).toUpperCase() + c.niveau!.slice(1) : null,
    }));
  }

  protected tone(level?: string): Tone { return TONE[(level ?? '').toLowerCase()] ?? 'muted'; }
  protected sensorLabel(name: string): string { return SENSOR_LABEL[name] ?? name; }

  protected health(name: string): string {
    const h = this.state()?.analyse?.sante?.[name];
    if (!h) return '';
    const parts = [];
    if (h.pct_5min != null) parts.push(`${Math.round(h.pct_5min)} % de lectures réussies (5 min)`);
    if (h.age_s != null) parts.push(`dernière il y a ${h.age_s.toFixed(1)} s`);
    return parts.join(' · ');
  }

  protected num(v: number | null | undefined, unit: string, digits = 1): string {
    return v == null ? '—' : `${v.toLocaleString('fr-CA', { minimumFractionDigits: digits, maximumFractionDigits: digits })}${unit}`;
  }
  protected clock(t: number): string { return new Date(t * 1000).toLocaleTimeString('fr-CA', { hour: '2-digit', minute: '2-digit' }); }
  protected when(t: number): string { return new Date(t * 1000).toLocaleString('fr-CA', { weekday: 'short', hour: '2-digit', minute: '2-digit', second: '2-digit' }); }
  protected uptime(s: number): string {
    const d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600);
    return d > 0 ? `${d} j ${h} h` : `${h} h ${Math.floor(s % 3600 / 60)} min`;
  }
}
