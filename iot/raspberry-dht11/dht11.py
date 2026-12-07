#!/usr/bin/env python3
"""
Capteur DHT11 sur Raspberry Pi -> MQTT (TLS) pour Divertiflix.

Lit température et humidité toutes les N secondes, écarte les lectures aberrantes (le DHT11 en produit), calcule le point de rosée
et l'humidex, puis publie un JSON sur le courtier MQTT :

    <racine>/dht11          {"temperature_c": 22.6, "humidite_pct": 30.0, "point_rosee_c": 4.1, "humidex": 21.6, ...}   (retenu)
    <racine>/dht11/etat     "en-ligne" / "hors-ligne"                                                                  (retenu, testament)

Racine par défaut : divertiflix/iot/<nom de la machine>, la même que la station « homepi ».

Configuration par variables d'environnement (voir dht11.env.example) ou options de ligne de commande (--help).
Sans capteur branché : --simulation (valeurs plausibles qui dérivent lentement), pratique pour tester le courtier et Grafana.
"""
from __future__ import annotations

import argparse
import json
import logging
import math
import os
import random
import signal
import socket
import ssl
import statistics
import sys
import time
from collections import deque

log = logging.getLogger("dht11")

# Plages physiques du DHT11 (fiche technique : 0-50 °C, 20-90 % HR ; on tolère un peu au-delà avant de rejeter).
T_MIN, T_MAX = -5.0, 60.0
H_MIN, H_MAX = 1.0, 99.0
# Saut maximal admis entre deux lectures successives (au-delà : lecture corrompue, typique du DHT11).
SAUT_T, SAUT_H = 5.0, 20.0


# --------------------------------------------------------------------------------------------- calculs

def point_rosee(t: float, h: float) -> float:
    """Formule de Magnus (a = 17,62 ; b = 243,12 °C), valable de -45 à 60 °C."""
    a, b = 17.62, 243.12
    g = math.log(max(h, 0.1) / 100.0) + a * t / (b + t)
    return b * g / (a - g)


def humidex(t: float, rosee: float) -> float:
    """Humidex d'Environnement Canada, à partir de la température et du point de rosée."""
    e = 6.11 * math.exp(5417.7530 * (1 / 273.16 - 1 / (273.15 + rosee)))
    return t + 0.5555 * (e - 10.0)


def confort(hx: float) -> str:
    if hx < 29:
        return "aucun inconfort"
    if hx < 35:
        return "un certain inconfort"
    if hx < 40:
        return "beaucoup d'inconfort"
    if hx < 46:
        return "danger"
    return "coup de chaleur imminent"


# --------------------------------------------------------------------------------------------- lecture

class Capteur:
    """DHT11 via la bibliothèque Adafruit (CircuitPython / Blinka), ou simulation."""

    def __init__(self, broche: int, simulation: bool):
        self.simulation = simulation
        self._t, self._h = 22.0, 40.0
        if simulation:
            self.dev = None
            return
        try:
            import adafruit_dht  # type: ignore
            import board  # type: ignore
        except ImportError:
            sys.exit("Bibliothèques absentes : pip install -r requirements.txt (ou --simulation pour tester sans capteur).")
        pin = getattr(board, f"D{broche}", None)
        if pin is None:
            sys.exit(f"Broche GPIO{broche} inconnue de la bibliothèque board.")
        # use_pulseio=False : lecture par bit-banging, sans le démon libgpiod_pulsein qui se bloque parfois sur Pi 4/5.
        self.dev = adafruit_dht.DHT11(pin, use_pulseio=False)

    def lire(self) -> tuple[float, float] | None:
        """(température °C, humidité %) ou None si la lecture a échoué (fréquent : le protocole du DHT11 est sensible au timing)."""
        if self.simulation:
            self._t += random.uniform(-0.1, 0.1)
            self._h = min(90, max(20, self._h + random.uniform(-0.5, 0.5)))
            return round(self._t, 1), round(self._h)
        try:
            t, h = self.dev.temperature, self.dev.humidity
        except RuntimeError as e:  # somme de contrôle, délai dépassé... : on réessaie au prochain tour
            log.debug("lecture échouée : %s", e)
            return None
        if t is None or h is None:
            return None
        return float(t), float(h)

    def fermer(self) -> None:
        if self.dev is not None:
            self.dev.exit()


class Filtre:
    """Rejette les valeurs hors plage ou les sauts impossibles, puis lisse par la médiane des 3 dernières lectures valides."""

    def __init__(self, taille: int = 3):
        self.t: deque[float] = deque(maxlen=taille)
        self.h: deque[float] = deque(maxlen=taille)

    def ajouter(self, t: float, h: float) -> tuple[float, float] | None:
        if not (T_MIN <= t <= T_MAX and H_MIN <= h <= H_MAX):
            log.info("lecture hors plage écartée : %.1f °C, %.0f %%", t, h)
            return None
        if self.t and (abs(t - statistics.median(self.t)) > SAUT_T or abs(h - statistics.median(self.h)) > SAUT_H):
            log.info("saut improbable écarté : %.1f °C, %.0f %%", t, h)
            # Un vrai changement brusque (fenêtre ouverte) finit par passer : on vide le filtre s'il se répète.
            self.t.clear(), self.h.clear()
            return None
        self.t.append(t)
        self.h.append(h)
        return statistics.median(self.t), statistics.median(self.h)


# --------------------------------------------------------------------------------------------- MQTT

def client_mqtt(args: argparse.Namespace, sujet_etat: str):
    try:
        import paho.mqtt.client as mqtt  # type: ignore
    except ImportError:
        sys.exit("paho-mqtt absent : pip install -r requirements.txt")

    c = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"dht11-{args.appareil}-{os.getpid()}")
    if args.utilisateur:
        c.username_pw_set(args.utilisateur, args.mot_de_passe or None)
    if args.tls:
        ctx = ssl.create_default_context(cafile=args.ca or None)
        if args.insecure:  # certificat auto-signé sans fichier CA : chiffré mais non vérifié, à éviter
            ctx.check_hostname = False
            ctx.verify_mode = ssl.CERT_NONE
        c.tls_set_context(ctx)
    c.will_set(sujet_etat, "hors-ligne", qos=1, retain=True)
    c.reconnect_delay_set(min_delay=1, max_delay=60)

    def on_connect(client, _userdata, _flags, reason, _props):
        if reason.is_failure:
            log.warning("courtier : connexion refusée (%s)", reason)
            return
        log.info("connecté au courtier %s:%s", args.hote, args.port)
        client.publish(sujet_etat, "en-ligne", qos=1, retain=True)

    def on_disconnect(_client, _userdata, _flags, reason, _props):
        if reason != 0:
            log.warning("courtier : déconnecté (%s), reconnexion automatique", reason)

    c.on_connect = on_connect
    c.on_disconnect = on_disconnect
    c.connect_async(args.hote, args.port, keepalive=30)
    c.loop_start()
    return c


# --------------------------------------------------------------------------------------------- programme

def options(argv: list[str] | None = None) -> argparse.Namespace:
    env = os.environ.get
    nom = env("DHT_APPAREIL", socket.gethostname().split(".")[0])
    p = argparse.ArgumentParser(description="DHT11 -> MQTT pour Divertiflix")
    p.add_argument("--broche", type=int, default=int(env("DHT_BROCHE", "4")), help="numéro GPIO (BCM) de la ligne DATA, défaut 4 (broche physique 7)")
    p.add_argument("--intervalle", type=float, default=float(env("DHT_INTERVALLE", "5")), help="secondes entre deux publications (min. 2)")
    p.add_argument("--appareil", default=nom, help="nom de l'appareil dans le sujet MQTT")
    p.add_argument("--racine", default=env("MQTT_RACINE", ""), help="racine des sujets (défaut divertiflix/iot/<appareil>)")
    p.add_argument("--proprietaire", default=env("DHT_PROPRIETAIRE", ""), help="responsable du capteur, publié avec les mesures")
    p.add_argument("--hote", default=env("MQTT_HOTE", "192.168.6.81"))
    p.add_argument("--port", type=int, default=int(env("MQTT_PORT", "8883")))
    p.add_argument("--utilisateur", default=env("MQTT_UTILISATEUR", ""))
    p.add_argument("--mot-de-passe", default=env("MQTT_MOT_DE_PASSE", ""))
    p.add_argument("--ca", default=env("MQTT_CA", ""), help="fichier de l'autorité du courtier (PEM)")
    p.add_argument("--sans-tls", dest="tls", action="store_false", default=env("MQTT_TLS", "1") != "0", help="MQTT en clair (tests locaux seulement)")
    p.add_argument("--insecure", action="store_true", default=env("MQTT_INSECURE", "0") == "1", help="ne pas vérifier le certificat (déconseillé)")
    p.add_argument("--simulation", action="store_true", default=env("DHT_SIMULATION", "0") == "1", help="pas de capteur : valeurs simulées")
    p.add_argument("--une-fois", action="store_true", help="une mesure valide affichée en JSON, sans MQTT (test du câblage)")
    p.add_argument("-v", "--verbeux", action="store_true")
    a = p.parse_args(argv)
    a.intervalle = max(2.0, a.intervalle)  # le DHT11 ne répond pas plus d'une fois par seconde ; 2 s laisse de la marge
    a.racine = (a.racine or f"divertiflix/iot/{a.appareil}").rstrip("/")
    return a


def mesure(t: float, h: float, args: argparse.Namespace, ok: int, ko: int) -> dict:
    r = point_rosee(t, h)
    hx = humidex(t, r)
    return {
        "capteur": "dht11",
        "appareil": args.appareil,
        "proprietaire": args.proprietaire or None,
        "temperature_c": round(float(t), 1),
        "humidite_pct": round(float(h), 1),
        "point_rosee_c": round(r, 1),
        "humidex": round(hx, 1),
        "confort": confort(hx),
        "lectures_ok": ok,
        "lectures_ko": ko,
        "simulation": args.simulation,
        "horodatage": int(time.time()),
    }


def main(argv: list[str] | None = None) -> int:
    args = options(argv)
    logging.basicConfig(level=logging.DEBUG if args.verbeux else logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    capteur, filtre = Capteur(args.broche, args.simulation), Filtre()
    ok = ko = 0

    if args.une_fois:
        for _ in range(15):
            v = capteur.lire()
            if v:
                print(json.dumps(mesure(*v, args, 1, 0), ensure_ascii=False, indent=2))
                capteur.fermer()
                return 0
            time.sleep(2)
        capteur.fermer()
        print("Aucune lecture valide en 30 s : vérifier le câblage (DATA sur GPIO%d, 3,3 V, masse) et la résistance de tirage." % args.broche, file=sys.stderr)
        return 1

    sujet, sujet_etat = f"{args.racine}/dht11", f"{args.racine}/dht11/etat"
    client = client_mqtt(args, sujet_etat)
    arret = False

    def stop(*_):
        nonlocal arret
        arret = True

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    log.info("DHT11 sur GPIO%d, publication toutes les %.0f s sur %s%s", args.broche, args.intervalle, sujet, " (simulation)" if args.simulation else "")

    prochain = time.monotonic()
    while not arret:
        v = capteur.lire()
        if v is None:
            ko += 1
            time.sleep(2)  # échec : nouvel essai rapide, sans attendre tout l'intervalle
            continue
        lisse = filtre.ajouter(*v)
        if lisse is None:
            ko += 1
            time.sleep(2)
            continue
        ok += 1
        if time.monotonic() >= prochain:
            data = mesure(*lisse, args, ok, ko)
            info = client.publish(sujet, json.dumps(data, ensure_ascii=False), qos=1, retain=True)
            log.debug("publié (%s) : %s", info.rc, data)
            prochain = time.monotonic() + args.intervalle
        # On attend jusqu'au prochain envoi, par pas courts pour réagir vite à l'arrêt.
        while not arret and time.monotonic() < prochain:
            time.sleep(0.2)

    log.info("arrêt demandé")
    client.publish(sujet_etat, "hors-ligne", qos=1, retain=True).wait_for_publish(timeout=3)
    client.loop_stop()
    client.disconnect()
    capteur.fermer()
    return 0


if __name__ == "__main__":
    sys.exit(main())
