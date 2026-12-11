# Inventaire Proxmox

Genere automatiquement chaque nuit a minuit (cron `export_proxmox_doc.py` sur le serveur web). Les VMs de test (nom contenant "test") sont exclues de cet inventaire.

## Noeud `proxmoxdiv`

- Statut : online
- CPU : 32 coeurs, charge actuelle 42.3%
- Memoire : 251.8 GiB totale, 135.5 GiB utilisee
- Disque (local) : 93.9 GiB totale, 39.6 GiB utilisee

## Machines virtuelles (QEMU)

| VMID | Nom | Statut | vCPU | RAM | Disque |
|---|---|---|---|---|---|
| 100 | OPNsense | running | 2 | 4.0 GiB | 32.0 GiB |
| 102 | webServer | running | 1 | 8.0 GiB | 32.0 GiB |
| 103 | DC01 | running | 4 | 32.0 GiB | 128.0 GiB |
| 106 | mail | running | 2 | 8.0 GiB | 40.0 GiB |
| 107 | jumphost | running | 4 | 8.2 GiB | 50.0 GiB |
| 109 | Audiobookshelf | running | 1 | 4.0 GiB | 32.0 GiB |
| 110 | freepbx | running | 2 | 4.0 GiB | 32.0 GiB |
| 111 | mosquitto | running | 1 | 1.0 GiB | 10.0 GiB |
| 112 | metrics | running | 2 | 4.0 GiB | 30.0 GiB |
| 113 | ClientWIN11 | running | 2 | 6.3 GiB | 64.0 GiB |
| 114 | ollama | running | 12 | 16.0 GiB | 40.0 GiB |
| 1001 | docker-host | running | 4 | 16.0 GiB | 40.0 GiB |

## Conteneurs (LXC)

| VMID | Nom | Statut | vCPU | RAM | Disque |
|---|---|---|---|---|---|
| 108 | debian | running | 1 | 2.0 GiB | 1.9 GiB |

## Stockage

| Nom | Type | Contenu | Utilise | Total | Partage |
|---|---|---|---|---|---|
| BackupServer | pbs | backup | 114.9 GiB | 495.9 GiB | oui |
| Main_storage | lvmthin | rootdir,images | 377.8 GiB | 1828.9 GiB | non |
| audiobookshelf | nfs | images,vztmpl,backup,rootdir | 6.7 GiB | 148.7 GiB | oui |
| local | dir | images,vztmpl,backup,rootdir,iso,import,snippets | 39.6 GiB | 93.9 GiB | non |
| local-lvm | lvmthin | images,rootdir | 0.0 GiB | 428.0 GiB | non |

*VMs de test exclues de cet inventaire : test-Emil, test-abdou, test-maxo.*
