import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Sensors, type PiSeries, type PiState } from './sensors';

const NOW = new Date('2026-12-07T18:30:00Z');
const T = Math.floor(NOW.getTime() / 1000);

const state = (over: Partial<PiState> = {}): PiState => ({
  appareil: 'homepi', version: '2.0', uptime_s: 447171, presence: false,
  mqtt: { connecte: true, hote: '192.168.6.81', racine: 'divertiflix/iot/homepi' },
  capteurs: [
    { nom: 'hcsr04', proprietaire: 'Abdoullah', etat: 'ok', mesures: { distance_cm: 98.2 } },
    { nom: 'dht11', proprietaire: 'Alexi et Maxence', etat: 'ok', mesures: { temperature_c: 22.6, humidite_pct: 30, point_rosee_c: 4.1, humidex: 21.6 } },
  ],
  analyse: {
    score: 100, verdict: 'Excellent', niveau: 'ok', visites: 5, mouvement: 'stable',
    sante: { dht11: { pct_5min: 100, age_s: 1.7 } },
    diagnostic: [{ id: 'activite', niveau: 'info', titre: 'Activité du jour', texte: '5 visite(s) aujourd\'hui' }],
    jour: { t_min: 22.4, t_max: 24.6, h_min: 13, h_max: 37 },
  },
  evenements: [{ type: 'absence', horodatage: T - 60, duree_s: 8.4, proche_cm: 38.9, visite: 5 }, { type: 'presence', horodatage: T - 68 }],
  ...over,
});

const series: PiSeries = {
  colonnes: ['ts', 'temperature_c', 'humidite_pct', 'distance_cm', 'presence'],
  lignes: [[T - 180, 22.4, 30, 98, 0], [T - 120, null, null, 97, 0], [T - 60, 22.6, 31, 40, 1]],
};

async function setup(s: PiState | null = state()) {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
  vi.setSystemTime(NOW);
  TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(Sensors);
  const ctl = TestBed.inject(HttpTestingController);
  fixture.detectChanges();
  ctl.expectOne('/api/admin/iot/liens').flush({ tableau: 'http://192.168.6.95:8080/', grafana: 'http://192.168.6.82:3000/d/divertiflix-iot', courtier: '192.168.6.81:8883 (TLS)' });
  const etat = ctl.expectOne('/api/admin/iot/etat');
  if (s) etat.flush(s); else etat.flush({ error: 'Station de capteurs injoignable.' }, { status: 502, statusText: 'Bad Gateway' });
  ctl.expectOne('/api/admin/iot/serie').flush(series);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, ctl, el: fixture.nativeElement as HTMLElement };
}

describe('Sensors', () => {
  afterEach(() => vi.useRealTimers());

  it('montre les valeurs du DHT11 et du HC-SR04, la liaison MQTT et les liens vers le Pi et Grafana', async () => {
    const { el } = await setup();
    const tiles = el.querySelector('.tiles')!.textContent!;
    expect(tiles).toContain('22,6 °C');
    expect(tiles).toContain('30 %');
    expect(tiles).toContain('98,2 cm');
    expect(tiles).toContain('100/100');
    // Sous chaque mesure, le responsable du capteur qui la produit.
    const owners = [...el.querySelectorAll('.tiles .tile')].map(t => [t.querySelector('small')!.textContent, t.querySelector('.owner')?.textContent ?? null]);
    expect(owners).toEqual([
      ['Température', 'Responsables : Alexi et Maxence'], ['Humidité', 'Responsables : Alexi et Maxence'], ['Point de rosée', 'Responsables : Alexi et Maxence'], ['Humidex', 'Responsables : Alexi et Maxence'],
      ['Distance', 'Responsable : Abdoullah'], ['Présence', null], ['Santé de la station', null],
    ]);
    expect(el.textContent).toContain('Connecté');
    expect(el.querySelector('.err')).toBeNull();   // pas de station secondaire en panne
    expect(el.textContent).toContain('Activité du jour');
    expect(el.textContent).toContain('8,4 s de présence');
    const links = [...el.querySelectorAll<HTMLAnchorElement>('.head-actions a')].map(a => [a.textContent!.trim(), a.getAttribute('href'), a.rel]);
    expect(links).toEqual([
      ['Tableau du Pi', 'http://192.168.6.95:8080/', 'noopener noreferrer'],
      ['Grafana', 'http://192.168.6.82:3000/d/divertiflix-iot', 'noopener noreferrer'],
    ]);
  });

  it('trace les 24 h sans inventer de valeur pendant un trou, et donne les mêmes données en tableau', async () => {
    const { el } = await setup();
    const charts = el.querySelectorAll('app-line-chart');
    expect(charts.length).toBe(3);
    expect(charts[0]!.querySelectorAll('path.line').length).toBe(2);   // le trou coupe la courbe de température
    expect(charts[2]!.querySelectorAll('path.line').length).toBe(1);
    const rows = [...el.querySelectorAll('table.data tbody tr')].map(r => [...r.querySelectorAll('td')].map(td => td.textContent!.trim()));
    expect(rows[0]!.slice(1)).toEqual(['22,6', '31', '40,0', 'oui']);
    expect(rows[1]!.slice(1, 3)).toEqual(['—', '—']);
  });

  it('relit l\'état toutes les 3 s et dit clairement quand le Pi ne répond pas', async () => {
    const { fixture, ctl, el } = await setup();
    await vi.advanceTimersByTimeAsync(3_000);
    ctl.expectOne('/api/admin/iot/etat').flush({ error: 'Station de capteurs injoignable.' }, { status: 502, statusText: 'Bad Gateway' });
    fixture.detectChanges();
    expect(el.querySelector('[role=alert]')?.textContent).toContain('injoignable');
    expect(el.querySelector('.tiles')).not.toBeNull();   // les dernières valeurs restent affichées

    await vi.advanceTimersByTimeAsync(3_000);
    ctl.expectOne('/api/admin/iot/etat').flush(state({ presence: true }));
    fixture.detectChanges();
    expect(el.querySelector('[role=alert]')).toBeNull();
    expect(el.querySelector('.tiles')!.textContent).toContain('Oui');
    ctl.verify();
  });

  it('affiche un capteur ajouté (photorésistance) avec son responsable, sa courbe, et signale une station muette', async () => {
    const withLdr = state({
      capteurs: [...state().capteurs, { nom: 'photoresistance', proprietaire: 'Émilien', etat: 'ok', niveau: 'clair', mesures: { luminosite_pct: 63.2, tension_v: 2.085 } }],
      stations: [{ url: 'http://192.168.6.95:8081', ok: true }, { url: 'http://192.168.6.96:8081', ok: false, erreur: 'Station de capteurs injoignable.' }],
    });
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
    vi.setSystemTime(NOW);
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(Sensors);
    const ctl = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
    ctl.expectOne('/api/admin/iot/liens').flush({ tableau: null, grafana: null, courtier: null });
    ctl.expectOne('/api/admin/iot/etat').flush(withLdr);
    ctl.expectOne('/api/admin/iot/serie').flush({
      colonnes: [...series.colonnes, 'luminosite_pct'],
      lignes: series.lignes.map((l, i) => [...l, i === 1 ? null : 50 + i]),
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;

    const tiles = [...el.querySelectorAll('.tiles .tile')].map(t => [t.querySelector('small')!.textContent, t.querySelector('.v')!.textContent, t.querySelector('.owner')?.textContent ?? null]);
    expect(tiles).toContainEqual(['Luminosité', '63 %', 'Responsable : Émilien']);
    expect(tiles).toContainEqual(['Tension', '2,09 V', 'Responsable : Émilien']);
    expect(tiles.find(t => t[0] === 'Température')![2]).toBe('Responsables : Alexi et Maxence');
    expect(el.textContent).toContain('Photorésistance · luminosité');
    const charts = [...el.querySelectorAll('app-line-chart figcaption strong')].map(c => c.textContent);
    expect(charts).toEqual(['Température', 'Humidité', 'Distance (HC-SR04)', 'Luminosité (photorésistance)']);
    expect(el.querySelector('.err[data-tone=warn]')?.textContent).toContain('192.168.6.96:8081 : Station de capteurs injoignable.');
    vi.useRealTimers();
  });

  it('photorésistance sur un GPIO (sans convertisseur) : « Clair » ou « Sombre » plutôt qu\'un pourcentage', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
    vi.setSystemTime(NOW);
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(Sensors);
    const ctl = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
    ctl.expectOne('/api/admin/iot/liens').flush({ tableau: null, grafana: null, courtier: null });
    ctl.expectOne('/api/admin/iot/etat').flush(state({
      capteurs: [{ nom: 'photoresistance', proprietaire: 'Émilien', etat: 'ok', niveau: 'sombre', mode: 'gpio', mesures: { luminosite_pct: 0 } }],
    }));
    ctl.expectOne('/api/admin/iot/serie').flush(series);
    fixture.detectChanges();
    const tile = [...(fixture.nativeElement as HTMLElement).querySelectorAll('.tiles .tile')].find(t => t.querySelector('small')!.textContent === 'Luminosité')!;
    expect(tile.querySelector('.v')!.textContent).toBe('Sombre');
    expect(tile.querySelector('.owner')!.textContent).toBe('Responsable : Émilien');
    vi.useRealTimers();
  });
});
