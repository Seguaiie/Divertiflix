#!/usr/bin/env python3
"""
Photorésistance (module S / + / -) sur Raspberry Pi -> MQTT (TLS) + petite API HTTP pour Divertiflix.

Le Pi n'a pas d'entrée analogique : la tension de la broche S passe par un convertisseur.
  --mode ads1115   (défaut) ADS1115 en I2C, adresse 0x48, entrée A0 : mesure fine (16 bits)
  --mode mcp3008   MCP3008 en SPI (CE0), canal 0 : 10 bits
  --mode gpio      S directement sur un GPIO : seulement « clair » / « sombre » (seuil fixe du module)
  --mode simulation  sans matériel : cycle jour/nuit accéléré, pour tester MQTT, l'API et le back-office

Publie toutes les N secondes :
    <racine>/photoresistance        {"luminosite_pct": 63.2, "tension_v": 2.085, "niveau": "clair", ...}   (retenu)
    <racine>/photoresistance/etat   "en-ligne" / "hors-ligne"                                            (retenu, testament)
et sert, au même format que la station « homepi » (lu par l'API Divertiflix, page Capteurs) :
    GET /api/etat    {"appareil": ..., "capteurs": [{"nom": "photoresistance", "proprietaire": ..., "mesures": {...}}]}
    GET /api/serie   {"colonnes": ["ts", "luminosite_pct"], "lignes": [[ts, valeur], ...]}   (24 h, une ligne par minute)

Configuration : variables d'environnement (photoresistance.env.example) ou options (--help).
"""
from __future__ import annotations

import argparse
import json
import logging
import math
import os
import signal
import socket
import ssl
import statistics
import sys
import threading
import time
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

log = logging.getLogger("photoresistance")

NOM = "photoresistance"
VREF = 3.3  # le module est alimenté en 3,3 V : la tension de S va de 0 à 3,3 V


# --------------------------------------------------------------------------------------------- lecture

class Lecteur:
    """Renvoie la tension de la broche S (volts), ou None si la lecture échoue."""

    def __init__(self, args: argparse.Namespace):
        self.mode = args.mode
        self._t0 = time.monotonic()
        if self.mode == "simulation":
            return
        if self.mode == "gpio":
            try:
                from gpiozero import DigitalInputDevice  # type: ignore
            except ImportError:
                sys.exit("gpiozero absent : sudo apt install python3-gpiozero (ou pip install gpiozero)")
            self.dev = DigitalInputDevice(args.broche, pull_up=None, active_state=True)
            return
        try:
            import board  # type: ignore
        except ImportError:
            sys.exit("Bibliothèques absentes : pip install -r requirements.txt (ou --mode simulation pour tester sans matériel).")
        if self.mode == "ads1115":
            import busio  # type: ignore
            import adafruit_ads1x15.ads1115 as ADS  # type: ignore
            from adafruit_ads1x15.analog_in import AnalogIn  # type: ignore
            try:
                ads = ADS.ADS1115(busio.I2C(board.SCL, board.SDA), address=args.adresse)
            except (ValueError, OSError) as e:
                sys.exit(f"ADS1115 introuvable à l'adresse 0x{args.adresse:02x} ({e}). I2C activé ? (sudo raspi-config nonint do_i2c 0 ; i2cdetect -y 1)")
            ads.gain = 1  # pleine échelle ±4,096 V : couvre 0-3,3 V
            self.chan = AnalogIn(ads, getattr(ADS, f"P{args.canal}"))
        elif self.mode == "mcp3008":
            import busio  # type: ignore
            import digitalio  # type: ignore
            import adafruit_mcp3xxx.mcp3008 as MCP  # type: ignore
            from adafruit_mcp3xxx.analog_in import AnalogIn  # type: ignore
            spi = busio.SPI(clock=board.SCK, MISO=board.MISO, MOSI=board.MOSI)
            mcp = MCP.MCP3008(spi, digitalio.DigitalInOut(board.CE0))
            self.chan = AnalogIn(mcp, getattr(MCP, f"P{args.canal}"))
        else:
            sys.exit(f"Mode inconnu : {self.mode}")

    def tension(self) -> float | None:
        if self.mode == "simulation":
            # Une « journée » toutes les 10 minutes, avec un peu de bruit.
            phase = (time.monotonic() - self._t0) / 600 * 2 * math.pi
            return max(0.0, min(VREF, VREF * (0.5 + 0.45 * math.sin(phase)) + (time.time_ns() % 7 - 3) * 0.004))
        try:
            if self.mode == "gpio":
                return VREF if self.dev.value else 0.0
            return float(self.chan.voltage)
        except (OSError, RuntimeError) as e:
            log.debug("lecture échouée : %s", e)
            return None

    def fermer(self) -> None:
        if self.mode == "gpio":
            self.dev.close()


def niveau(pct: float) -> str:
    if pct < 5:
        return "noir"
    if pct < 20:
        return "sombre"
    if pct < 50:
        return "tamisé"
    if pct < 80:
        return "clair"
    return "très lumineux"


# --------------------------------------------------------------------------------------------- état partagé

class Etat:
    """Dernière mesure et série des 24 dernières heures (moyenne par minute), lues par l'API HTTP."""

    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.verrou = threading.Lock()
        self.mesure: dict | None = None
        self.ok = self.ko = 0
        self.serie: deque[list] = deque(maxlen=24 * 60)
        self._minute: int | None = None
        self._cumul: list[float] = []
        self.mqtt_connecte = False
        self.debut = time.time()

    def ajouter(self, mesure: dict) -> None:
        with self.verrou:
            self.mesure = mesure
            minute = int(mesure["horodatage"] // 60 * 60)
            if self._minute is not None and minute != self._minute and self._cumul:
                self.serie.append([self._minute, round(statistics.fmean(self._cumul), 1)])
                self._cumul = []
            self._minute = minute
            self._cumul.append(mesure["luminosite_pct"])

    def json_etat(self) -> dict:
        with self.verrou:
            m = self.mesure
            age = time.time() - m["horodatage"] if m else None
            frais = age is not None and age < max(30, 6 * self.args.intervalle)
            return {
                "appareil": self.args.appareil,
                "version": "1.0",
                "simulation": self.args.mode == "simulation",
                "uptime_s": int(time.time() - self.debut),
                "maintenant": time.time(),
                "mqtt": {"connecte": self.mqtt_connecte, "hote": self.args.hote, "racine": self.args.racine},
                "capteurs": [{
                    "nom": NOM,
                    "proprietaire": self.args.proprietaire or None,
                    "etat": "ok" if frais else "ko",
                    "detail": "" if frais else ("aucune mesure encore" if m is None else f"dernière mesure il y a {int(age)} s"),
                    "mesures": {k: m[k] for k in ("luminosite_pct", "tension_v") if k in m} if m else {},
                    "niveau": m["niveau"] if m else None,
                    "mode": self.args.mode,
                    "ok": self.ok,
                    "ko": self.ko,
                }],
            }

    def json_serie(self) -> dict:
        with self.verrou:
            lignes = list(self.serie)
            if self._minute is not None and self._cumul:
                lignes.append([self._minute, round(statistics.fmean(self._cumul), 1)])
        return {"colonnes": ["ts", "luminosite_pct"], "lignes": lignes}


def serveur_http(etat: Etat, port: int) -> ThreadingHTTPServer:
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):  # noqa: N802
            if self.path.split("?")[0] == "/api/etat":
                corps = etat.json_etat()
            elif self.path.split("?")[0] == "/api/serie":
                corps = etat.json_serie()
            else:
                self.send_error(404)
                return
            data = json.dumps(corps, ensure_ascii=False).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, *_):  # pas une ligne de journal par requête
            pass

    srv = ThreadingHTTPServer(("0.0.0.0", port), Handler)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv


# --------------------------------------------------------------------------------------------- MQTT

def client_mqtt(args: argparse.Namespace, etat: Etat, sujet_etat: str):
    try:
        import paho.mqtt.client as mqtt  # type: ignore
    except ImportError:
        sys.exit("paho-mqtt absent : pip install -r requirements.txt")
    c = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"{NOM}-{args.appareil}-{os.getpid()}")
    if args.utilisateur:
        c.username_pw_set(args.utilisateur, args.mot_de_passe or None)
    if args.tls:
        ctx = ssl.create_default_context(cafile=args.ca or None)
        if args.insecure:
            ctx.check_hostname = False
            ctx.verify_mode = ssl.CERT_NONE
        c.tls_set_context(ctx)
    c.will_set(sujet_etat, "hors-ligne", qos=1, retain=True)
    c.reconnect_delay_set(min_delay=1, max_delay=60)

    def on_connect(client, _u, _f, reason, _p):
        if reason.is_failure:
            log.warning("courtier : connexion refusée (%s)", reason)
            return
        etat.mqtt_connecte = True
        log.info("connecté au courtier %s:%s", args.hote, args.port)
        client.publish(sujet_etat, "en-ligne", qos=1, retain=True)

    def on_disconnect(_c, _u, _f, reason, _p):
        etat.mqtt_connecte = False
        if reason != 0:
            log.warning("courtier : déconnecté (%s), reconnexion automatique", reason)

    c.on_connect, c.on_disconnect = on_connect, on_disconnect
    c.connect_async(args.hote, args.port, keepalive=30)
    c.loop_start()
    return c


# --------------------------------------------------------------------------------------------- programme

def options(argv: list[str] | None = None) -> argparse.Namespace:
    env = os.environ.get
    p = argparse.ArgumentParser(description="Photorésistance -> MQTT + API HTTP pour Divertiflix")
    p.add_argument("--mode", choices=["ads1115", "mcp3008", "gpio", "simulation"], default=env("LDR_MODE", "ads1115"))
    p.add_argument("--canal", type=int, choices=range(0, 8), default=int(env("LDR_CANAL", "0")), help="entrée du convertisseur (A0 = 0)")
    p.add_argument("--adresse", type=lambda s: int(s, 0), default=int(env("LDR_ADRESSE", "0x48"), 0), help="adresse I2C de l'ADS1115")
    p.add_argument("--broche", type=int, default=int(env("LDR_BROCHE", "17")), help="GPIO (BCM) en mode gpio, défaut 17 (broche 11)")
    p.add_argument("--inverser", action="store_true", default=env("LDR_INVERSER", "0") == "1",
                   help="la tension BAISSE quand la lumière augmente (dépend du câblage du module)")
    p.add_argument("--intervalle", type=float, default=float(env("LDR_INTERVALLE", "5")), help="secondes entre deux publications")
    p.add_argument("--appareil", default=env("LDR_APPAREIL", socket.gethostname().split(".")[0]))
    p.add_argument("--proprietaire", default=env("LDR_PROPRIETAIRE", "Émilien"))
    p.add_argument("--port-http", type=int, default=int(env("LDR_PORT_HTTP", "8081")), help="0 = pas d'API HTTP")
    p.add_argument("--racine", default=env("MQTT_RACINE", ""))
    p.add_argument("--hote", default=env("MQTT_HOTE", "192.168.6.81"))
    p.add_argument("--port", type=int, default=int(env("MQTT_PORT", "8883")))
    p.add_argument("--utilisateur", default=env("MQTT_UTILISATEUR", ""))
    p.add_argument("--mot-de-passe", default=env("MQTT_MOT_DE_PASSE", ""))
    p.add_argument("--ca", default=env("MQTT_CA", ""))
    p.add_argument("--sans-tls", dest="tls", action="store_false", default=env("MQTT_TLS", "1") != "0")
    p.add_argument("--insecure", action="store_true", default=env("MQTT_INSECURE", "0") == "1")
    p.add_argument("--sans-mqtt", action="store_true", default=env("LDR_SANS_MQTT", "0") == "1", help="API HTTP seulement (pas d'identifiants MQTT)")
    p.add_argument("--une-fois", action="store_true", help="une mesure affichée en JSON, sans MQTT ni HTTP (test du câblage)")
    p.add_argument("-v", "--verbeux", action="store_true")
    a = p.parse_args(argv)
    a.intervalle = max(1.0, a.intervalle)
    a.racine = (a.racine or f"divertiflix/iot/{a.appareil}").rstrip("/")
    return a


def mesurer(lecteur: Lecteur, args: argparse.Namespace) -> dict | None:
    """Médiane de 5 lectures rapprochées : écarte un pic isolé (néon, ombre de passage)."""
    v = [x for x in (lecteur.tension() for _ in range(5)) if x is not None]
    if not v:
        return None
    t = statistics.median(v)
    pct = max(0.0, min(100.0, t / VREF * 100))
    if args.inverser:
        pct = 100.0 - pct
    if args.mode == "gpio":
        # S branché directement sur un GPIO : seulement au-dessus ou en dessous du seuil (~1,6 V) du Pi. 100 = clair, 0 = sombre ;
        # pas de tension à publier, elle n'est pas mesurée.
        return {
            "capteur": NOM, "appareil": args.appareil, "proprietaire": args.proprietaire or None,
            "luminosite_pct": pct, "niveau": "clair" if pct >= 50 else "sombre", "mode": args.mode, "horodatage": int(time.time()),
        }
    return {
        "capteur": NOM,
        "appareil": args.appareil,
        "proprietaire": args.proprietaire or None,
        "luminosite_pct": round(pct, 1),
        "tension_v": round(t, 3),
        "niveau": niveau(pct),
        "mode": args.mode,
        "horodatage": int(time.time()),
    }


def main(argv: list[str] | None = None) -> int:
    args = options(argv)
    logging.basicConfig(level=logging.DEBUG if args.verbeux else logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    lecteur = Lecteur(args)

    if args.une_fois:
        m = mesurer(lecteur, args)
        lecteur.fermer()
        if m is None:
            print("Aucune lecture : vérifier le câblage (S vers A0, + sur 3,3 V, - sur la masse).", file=sys.stderr)
            return 1
        print(json.dumps(m, ensure_ascii=False, indent=2))
        return 0

    etat = Etat(args)
    srv = serveur_http(etat, args.port_http) if args.port_http else None
    sujet, sujet_etat = f"{args.racine}/{NOM}", f"{args.racine}/{NOM}/etat"
    client = None if args.sans_mqtt else client_mqtt(args, etat, sujet_etat)

    arret = threading.Event()
    signal.signal(signal.SIGTERM, lambda *_: arret.set())
    signal.signal(signal.SIGINT, lambda *_: arret.set())
    log.info("photorésistance (%s), toutes les %.0f s%s%s", args.mode, args.intervalle,
             f", MQTT {sujet}" if client else ", sans MQTT", f", HTTP :{args.port_http}" if srv else "")

    while not arret.is_set():
        m = mesurer(lecteur, args)
        if m is None:
            etat.ko += 1
        else:
            etat.ok += 1
            etat.ajouter(m)
            if client:
                client.publish(sujet, json.dumps(m, ensure_ascii=False), qos=1, retain=True)
            log.debug("%s", m)
        arret.wait(args.intervalle)

    log.info("arrêt demandé")
    if client:
        client.publish(sujet_etat, "hors-ligne", qos=1, retain=True).wait_for_publish(timeout=3)
        client.loop_stop()
        client.disconnect()
    if srv:
        srv.shutdown()
    lecteur.fermer()
    return 0


if __name__ == "__main__":
    sys.exit(main())
