# DHT11 sur Raspberry Pi → MQTT

Lit un DHT11 (température, humidité), écarte les lectures aberrantes, calcule le point de rosée et l'humidex, et publie le tout
en JSON sur le courtier MQTT de la maison (`192.168.6.81:8883`, TLS). Les valeurs sont visibles dans le back-office Divertiflix
(page **Capteurs**), sur le tableau du Pi et dans Grafana.

## Câblage

| DHT11 | Raspberry Pi |
|---|---|
| VCC | 3,3 V (broche 1) |
| DATA | GPIO4 (broche 7) |
| GND | masse (broche 6) |

Un module DHT11 sur carte (3 broches) a déjà sa résistance de tirage. Un capteur nu (4 broches) en demande une de 10 kΩ entre
DATA et 3,3 V. Alimenter en 3,3 V : en 5 V, la ligne DATA enverrait du 5 V sur un GPIO qui n'en supporte que 3,3.

## Installation (Raspberry Pi OS Bookworm)

```bash
sudo apt install -y python3-venv python3-dev libgpiod2
sudo useradd --system --no-create-home --groups gpio dht11
sudo mkdir -p /opt/divertiflix-dht11 /etc/divertiflix
sudo cp dht11.py requirements.txt /opt/divertiflix-dht11/
sudo python3 -m venv /opt/divertiflix-dht11/venv
sudo /opt/divertiflix-dht11/venv/bin/pip install -r /opt/divertiflix-dht11/requirements.txt

# Câblage : une mesure affichée, sans MQTT
sudo -u dht11 /opt/divertiflix-dht11/venv/bin/python /opt/divertiflix-dht11/dht11.py --une-fois

# Configuration (identifiants du courtier, autorité TLS)
sudo cp dht11.env.example /etc/divertiflix/dht11.env && sudo chmod 600 /etc/divertiflix/dht11.env
sudo nano /etc/divertiflix/dht11.env
# Autorité du courtier : copier son certificat (PEM) en /etc/divertiflix/mqtt-ca.pem

sudo cp dht11.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now dht11
journalctl -u dht11 -f
```

## Messages publiés

Racine : `divertiflix/iot/<nom du Pi>` (`MQTT_RACINE` pour la changer).

| Sujet | Contenu | Retenu |
|---|---|---|
| `<racine>/dht11` | `{"temperature_c": 22.6, "humidite_pct": 30.0, "point_rosee_c": 4.1, "humidex": 21.6, "confort": "aucun inconfort", "lectures_ok": 120, "lectures_ko": 3, "horodatage": 1796669658, …}` | oui |
| `<racine>/dht11/etat` | `en-ligne`, ou `hors-ligne` (arrêt propre ou testament MQTT si le Pi disparaît) | oui |

Vérifier depuis un poste qui a les identifiants :

```bash
mosquitto_sub -h 192.168.6.81 -p 8883 --cafile mqtt-ca.pem -u <utilisateur> -P <mot de passe> -t 'divertiflix/iot/+/dht11/#' -v
```

## Fiabilité

- Le DHT11 rate souvent une lecture (protocole très sensible au timing) : un échec est réessayé 2 s plus tard, sans publier.
- Une valeur hors plage (< -5 °C, > 60 °C, humidité hors 1-99 %) ou un saut impossible (> 5 °C ou > 20 % d'un coup) est écarté ;
  la publication est la médiane des 3 dernières lectures valides.
- Précision du DHT11 : ±2 °C et ±5 % HR, résolution de 1 °C / 1 %. Pour mieux, un DHT22 ou un SHT31.

## Tester sans capteur

```bash
python3 dht11.py --simulation --une-fois
python3 dht11.py --simulation --sans-tls --hote 127.0.0.1 --port 1883 --appareil test-pi --intervalle 2   # Mosquitto local
```
