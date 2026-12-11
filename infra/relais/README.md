# Portail public : https://divertiflix.stream

Le réseau du serveur ne laisse sortir que TCP 80, 443, 8080 et 8443 : un tunnel Cloudflare (port 7844) ne peut pas partir
du serveur. Un petit relais AWS Lightsail (Ubuntu 24.04, ca-central-1, IP fixe 15.222.189.111) fait le lien.

```
Visiteur → Cloudflare (divertiflix.stream, www) → cloudflared sur le relais (tunnel « divertiflix »)
        → 127.0.0.1:8088 du relais ← tunnel SSH inversé (port 443, autossh) ← serveur Divertiflix 127.0.0.1:8088 (nginx)
```

- **Portail seulement** : sur le port 8088, nginx répond 404 à `/admin/` et `/api/admin/`. Le back-office reste sur le réseau
  interne (`backend.home.arpa`).
- **Adresse réelle des visiteurs** : cloudflared ajoute X-Forwarded-For, nginx la lit pour les requêtes venues de 127.0.0.1
  (`TRUSTED_PROXY=127.0.0.1`).
- **Côté serveur** : `divertiflix-relais.service` (ce dossier) dans /etc/systemd/system, clé `~adminweb/.ssh/id_ed25519_tunnel`.
- **Côté relais** :
  - utilisateur `tunnel` sans shell, clé limitée à `permitlisten="127.0.0.1:8088"` ;
  - SSH écoute aussi sur 443 (`/etc/ssh/sshd_config.d/10-port443.conf`) ;
  - pare-feu Lightsail : 443 ouvert seulement depuis l'IP publique du réseau (192.219.75.2) ; 22 pour la console AWS ;
  - `cloudflared.service`, jeton du tunnel dans `/etc/cloudflared/token` (600, root).

Vérifications :

```bash
systemctl status divertiflix-relais                       # serveur : tunnel SSH actif
ssh -p 443 -i ~/.ssh/id_ed25519_vps ubuntu@15.222.189.111 systemctl status cloudflared   # relais
curl -sI https://divertiflix.stream/ | head -1            # 200
curl -sI https://divertiflix.stream/admin/ | head -1      # 404
```
