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

## Comment un anime est reconnu

Dans l'ordre :

1. le titre est dans la liste « toujours anime » ;
2. un dossier du même titre existe déjà côté animes (ou côté séries, qui l'emporte alors) ;
3. le nom commence par `[Equipe]`, contient une équipe connue, utilise une numérotation
   sans saison (`Titre - 12`), ou le fichier est dans un sous-dossier `anime`.

`Titre.S01E01.MULTi.1080p-XXX.mkv` ne contient aucun de ces indices : il part en séries,
sauf si le titre est dans la liste ou déjà présent côté animes.

## Limites

- Les archives (.rar, .zip) ne sont pas extraites.
- Les sous-titres sont rangés s'ils sont à côté de la vidéo et portent le même nom.

## Développement

Compiler avec Docker (Jellyfin 10.11 : remplacer `net10.0` par `net9.0`) :

```sh
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet publish -c Release -f net10.0 -o dist
```

Publier une version : augmenter le numéro du fichier `VERSION` et pousser sur `main`.
Le workflow compile, crée la release et met à jour `manifest.json`.
