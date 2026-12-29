# Tri Auto pour Jellyfin

Surveille un ou plusieurs dossiers de téléchargement et range les vidéos terminées.

```
Films/Dune (2021)/Dune.2021.MULTi.1080p.mkv
Series/The Office (2005)/Season 02/The.Office.2005.S02E03.mkv
Animes/Sousou no Frieren/Season 01/[SubsPlease] Sousou no Frieren - 12 (1080p).mkv
```

Les fichiers gardent leur nom d'origine. Rien n'est jamais écrasé.

## Installer depuis Jellyfin

1. Tableau de bord > Extensions > gérer les dépôts, puis ajouter un dépôt avec cette adresse :
   `https://raw.githubusercontent.com/Nathan-Fromentin/jellyfin-plugin-triauto/main/manifest.json`
2. Installer « Tri Auto » depuis le catalogue, puis redémarrer Jellyfin.

Compatible avec Jellyfin 12.x et 10.11.x. Ce dépôt GitHub doit rester public.

Jellyfin doit avoir le droit d'écrire dans les dossiers de téléchargement et de destination.
Avec Docker, ces dossiers doivent être montés dans le conteneur, sans `:ro`.

## Régler

Commencer avec « Simulation » cochée, enregistrer, cliquer sur « Trier maintenant »,
puis chercher « Tri Auto » dans les logs. Décocher quand le résultat convient.

- **Torrents en partage** : choisir « Lien physique » pour continuer à partager. Téléchargements et
  médiathèque doivent être sur le même système de fichiers (même volume monté avec Docker),
  sinon le plugin fait une copie.
- **Téléchargements en cours** : un fichier est traité quand il n'a pas changé pendant 120 s.
  Un torrent en pause peut tromper ce contrôle : configurer un dossier séparé pour les
  téléchargements incomplets dans le client torrent, et ne pas le surveiller.

## Gestionnaire de téléchargement

Le bouton « Téléchargements » apparaît en haut de l'interface web pour les administrateurs. La page
est aussi dans le menu du tableau de bord.

- **Liens directs** : `http` et `https`, un par ligne.
- **1fichier** : avec l'e-mail et le mot de passe du compte, ou avec une clé API (réservée aux abonnés).
  La clé est prioritaire si elle est remplie. Avec un compte gratuit, les téléchargements se font un par
  un en respectant les délais du site. Les dossiers partagés (`/dir/`) ne sont pas pris en charge.
  La connexion par identifiants lit les pages du site : elle peut cesser de marcher si 1fichier les change.
  Son déroulé s'inspire de l'extension 1fichier de [pyLoad](https://github.com/pyload/pyload).
- Pause, reprise après coupure ou redémarrage, plusieurs téléchargements à la fois (1 à 5).
- Le nom de dossier facultatif crée un sous-dossier et aide au tri (« Dark S02 »).

Le mot de passe et la clé API sont enregistrés en clair dans la configuration de Jellyfin.
Le bouton est ajouté à la page au moment de son envoi : aucun fichier de Jellyfin n'est modifié.
Il n'apparaît pas dans les applications qui n'utilisent pas l'interface web (téléviseurs notamment).

## Archives

Avec « Extraire les vidéos des archives », le plugin ouvre les `.rar` (y compris `.part1.rar` et `.r00`),
`.zip` et `.7z` (y compris `.001`), en extrait seulement les vidéos et leurs sous-titres, puis les range.
L'extraction se fait dans un dossier temporaire `Nom.triauto`, à côté de l'archive : prévoir la place.
Une archive abîmée ou incomplète est signalée dans les logs et laissée en place.
L'archive est conservée, sauf si la suppression est cochée.

L'extraction utilise [SharpCompress](https://github.com/adamhathcock/sharpcompress) (licence MIT).

## Comment un anime est reconnu

Dans l'ordre :

1. le titre est dans la liste « toujours anime » ;
2. un dossier du même titre existe déjà côté animes (ou côté séries, qui l'emporte alors) ;
3. le nom commence par `[Equipe]`, contient une équipe connue, utilise une numérotation
   sans saison (`Titre - 12`), ou le fichier est dans un sous-dossier `anime`.

`Titre.S01E01.MULTi.1080p-XXX.mkv` ne contient aucun de ces indices : il part en séries,
sauf si le titre est dans la liste ou déjà présent côté animes.

## Limites

- Archives : les ZIP découpés en `.z01`, les archives protégées par mot de passe et les archives
  contenues dans une autre archive ne sont pas extraits.
- Les sous-titres sont rangés s'ils sont à côté de la vidéo et portent le même nom.

## Développement

Compiler avec Docker (Jellyfin 10.11 : remplacer `net10.0` par `net9.0`) :

```sh
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet publish -c Release -f net10.0 -o dist
```

Publier une version : augmenter le numéro du fichier `VERSION` et pousser sur `main`.
Le workflow compile, crée la release et met à jour `manifest.json`.
