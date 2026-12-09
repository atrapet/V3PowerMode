# V3PowerMode

Remplaçant léger de **Minisforum Space** pour changer le mode de puissance (Silencieux / Équilibré / Performance) de la tablette **Minisforum V3** (Ryzen 7 8840U).

C'est une app de 21 Ko qui vit dans la zone de notification, au lieu de l'app Electron de 150 Mo.

## Fonctions

- Pastille dans la zone de notification : **S** bleu, **É** vert, **P** rouge. Un clic gauche ouvre le menu, avec de gros éléments pour le tactile.
- Changement de mode **vérifié** : l'app relit le mode après l'avoir appliqué et réessaie jusqu'à 3 fois si besoin.
- Vitesse du ventilateur affichée.
- Réapplique le mode choisi au démarrage et au réveil de veille.
- Option « Auto secteur / batterie », avec un mode pour chaque cas.
- Démarrage avec Windows par tâche planifiée, sans invite UAC.
- Ligne de commande : `V3PowerMode.exe silent|balanced|performance|status`

## Protocole EC (rétro-ingénierie de `minisforum.dll`)

| Action | Port `0x6C` (commande) | Port `0x68` (données) | Réponse |
|---|---|---|---|
| Changer de mode | `0xDE` | `1` Silencieux / `2` Équilibré / `3` Performance | — |
| Lire le mode | `0xDE` | `0x04` | `0xB0` / `0xB1` / `0xB2` |
| Ventilateur | `0xD5` | `0x18` (octet bas), `0x19` (octet haut) | tr/min |

Avant chaque écriture, attendre que le bit IBF (bit 1 du port `0x6C`) soit à 0. Avant chaque lecture, attendre que le bit OBF (bit 0) soit à 1.

## Prérequis et avertissement de sécurité

L'accès aux ports de l'EC passe par le pilote **WinRing0**. On utilise la version modifiée et signée par Minisforum, fournie avec Minisforum Space. Attention : dans cette version, `InitializeOls(char* driverDir)` prend un paramètre, le dossier qui contient `WinRing0x64.sys`.

Windows 11 bloque ce pilote par défaut. Pour qu'il se charge, il faut désactiver dans **Sécurité Windows > Sécurité de l'appareil > Isolation du noyau** :
- **Intégrité de la mémoire**
- **Liste de blocage des pilotes vulnérables de Microsoft**

puis redémarrer.

⚠️ C'est une vraie baisse de sécurité. Tant que le pilote est chargé, sa faille connue (CVE-2020-14979) permet à n'importe quel programme d'accéder à la mémoire physique. L'app décharge le pilote quand on la quitte.

Les binaires WinRing0 ne sont **pas** inclus dans ce dépôt. `build.cmd` les copie depuis l'installation de Minisforum Space (`C:\Program Files\Minisforum Space\resources\assets\dll\`).

## Compilation et installation

Il n'y a rien à installer : on utilise le `csc.exe` de .NET Framework 4.x, présent sur Windows.

```bat
build.cmd
```

Puis, **dans un PowerShell administrateur** :

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1
```

`install.ps1` installe l'app dans `C:\Program Files\V3PowerMode`, désactive le lancement automatique de Minisforum Space, crée la tâche planifiée et lance l'app.
