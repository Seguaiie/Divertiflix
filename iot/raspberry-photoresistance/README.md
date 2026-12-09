# Photorésistance sur Raspberry Pi → MQTT + back-office Divertiflix

Responsable : Émilien.

Mesure la luminosité (0-100 %) avec le module photorésistance (broches **S**, **+**, **−**), la publie sur MQTT et la sert en HTTP
au même format que la station « homepi ». L'API Divertiflix la lit (`Iot__Stations__0`) et la page **Capteurs** du back-office
l'affiche avec sa courbe sur 24 h.

## Pourquoi un convertisseur

Le Raspberry Pi n'a pas d'entrée analogique, et ce module n'a pas de comparateur : sa broche S sort une tension qui varie avec la
lumière. Il faut donc un convertisseur analogique-numérique. Sans convertisseur, `--mode gpio` ne donne que clair ou sombre, avec un
seuil fixe.

## Câblage actuel : S sur la broche 11 (GPIO17), sans convertisseur

| Photorésistance | Raspberry Pi |
|---|---|
| **S** | GPIO17, broche 11 |
| **+** | 3,3 V, broche 17 (pas 5 V : un GPIO ne supporte que 3,3 V) |
| **−** | masse, broche 9 |

`LDR_MODE=gpio` (déjà réglé dans `photoresistance.env.example`). Le Pi lit la broche comme haute ou basse : le back-office montre
« clair » (100 %) ou « sombre » (0 %). Le seuil (~1,6 V) dépend de la résistance fixe du module ; si le résultat est inversé (sombre
en pleine lumière), mettre `LDR_INVERSER=1`. Pour une vraie mesure graduée, ajouter un ADS1115 comme ci-dessous.

## Câblage avec un ADS1115 (mesure graduée)

| De | Vers |
|---|---|
| ADS1115 VDD | 3,3 V, broche 17 (la broche 1 sert déjà au DHT11) |
| ADS1115 GND | masse, broche 9 |
| ADS1115 SCL | GPIO3, broche 5 |
| ADS1115 SDA | GPIO2, broche 3 |
| ADS1115 ADDR | masse (adresse 0x48) |
| Photorésistance **+** | 3,3 V (pas 5 V : l'entrée A0 ne doit pas dépasser la tension d'alimentation de l'ADS1115) |
| Photorésistance **−** | masse |
| Photorésistance **S** | A0 |

Avant de brancher, vérifier que les broches sont libres : `pinout`, puis `pinctrl get` (ou `raspi-gpio get`). Le DHT11 et le
HC-SR04 sont déjà sur le connecteur.

Variante MCP3008 (SPI) : VDD et VREF sur 3,3 V, AGND et DGND à la masse, CLK sur GPIO11 (broche 23), DOUT sur GPIO9 (broche 21),
DIN sur GPIO10 (broche 19), CS sur GPIO8 (broche 24), S de la photorésistance sur CH0. Puis `LDR_MODE=mcp3008`.

## Installation

```bash
sudo raspi-config nonint do_i2c 0             # (do_spi 0 pour le MCP3008)
sudo apt install -y python3-venv i2c-tools
i2cdetect -y 1                                # « 48 » doit apparaître

sudo useradd --system --no-create-home --groups gpio,i2c,spi capteurs
sudo mkdir -p /opt/divertiflix-photoresistance /etc/divertiflix
sudo cp photoresistance.py requirements.txt /opt/divertiflix-photoresistance/
sudo python3 -m venv /opt/divertiflix-photoresistance/venv
sudo /opt/divertiflix-photoresistance/venv/bin/pip install -r /opt/divertiflix-photoresistance/requirements.txt

# Câblage : une mesure, puis la même avec la main sur le capteur
sudo -u capteurs /opt/divertiflix-photoresistance/venv/bin/python /opt/divertiflix-photoresistance/photoresistance.py --une-fois
# Si la luminosité BAISSE quand on éclaire : LDR_INVERSER=1 dans le fichier de configuration.

sudo cp photoresistance.env.example /etc/divertiflix/photoresistance.env && sudo chmod 600 /etc/divertiflix/photoresistance.env
sudo nano /etc/divertiflix/photoresistance.env   # sans identifiants MQTT : LDR_SANS_MQTT=1
sudo cp photoresistance.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now photoresistance
journalctl -u photoresistance -f
curl -s localhost:8081/api/etat
```

Côté serveur Divertiflix, une ligne dans `/opt/divertiflix/.env`, puis `sudo systemctl restart divertiflix-api` :

```
Iot__Stations__0=http://<ip du Pi>:8081
```

## Ce qui est publié

| Où | Contenu |
|---|---|
| MQTT `divertiflix/iot/<Pi>/photoresistance` (retenu) | `{"luminosite_pct": 63.2, "tension_v": 2.085, "niveau": "clair", "proprietaire": "Émilien", "horodatage": …}` |
| MQTT `…/photoresistance/etat` (retenu, testament) | `en-ligne` / `hors-ligne` |
| HTTP `GET /api/etat` | `{"appareil": …, "capteurs": [{"nom": "photoresistance", "proprietaire": "Émilien", "etat": "ok", "mesures": {…}}]}` |
| HTTP `GET /api/serie` | `{"colonnes": ["ts", "luminosite_pct"], "lignes": [[ts, %], …]}` : 24 h, moyenne par minute, en mémoire (vide après un redémarrage) |

Niveaux : noir (< 5 %), sombre (< 20 %), tamisé (< 50 %), clair (< 80 %), très lumineux. La valeur est relative au module (rapport
de tension), pas des lux. Chaque mesure est la médiane de 5 lectures rapprochées, ce qui écarte un pic isolé.

## Tester sans matériel

```bash
python3 photoresistance.py --mode simulation --une-fois
python3 photoresistance.py --mode simulation --sans-mqtt --intervalle 1    # puis curl localhost:8081/api/etat
```
