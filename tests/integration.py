"""Lance Jellyfin avec le plugin et vérifie où arrivent les fichiers."""
import hashlib
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile

image, dlls = sys.argv[1], pathlib.Path(sys.argv[2])
base = pathlib.Path(tempfile.mkdtemp())
config, media, src = base / "config", base / "media", base / "src"
dl = media / "dl"
plugins = config / "plugins"
(plugins / "configurations").mkdir(parents=True)
shutil.copytree(dlls, plugins / "TriAuto")
for d in ("dl", "films", "series", "animes"):
    (media / d).mkdir(parents=True)
src.mkdir()
expected = {}


def video(name, target, mb=3):
    p = src / name
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_bytes(os.urandom(mb * 1024 * 1024))
    if target:
        expected[target] = hashlib.md5(p.read_bytes()).hexdigest()
    return name


def run(*cmd):
    subprocess.run(cmd, cwd=src, check=True, stdout=subprocess.DEVNULL)


def folder(name):
    d = dl / name
    d.mkdir(parents=True)
    return d


# Fichier ordinaire dans un sous-dossier
n = video("Inception.2010.1080p.mkv", "films/Inception (2010)/Inception.2010.1080p.mkv")
shutil.move(src / n, folder("a/b") / n)
# RAR5 en volumes .partN, vidéo au nom peu parlant
n = video("grp-dn.mkv", "films/Dune (2021)/grp-dn.mkv", 5)
run("rar", "a", "-ep", "-v2m", str(folder("Dune.2021.MULTi.1080p-GRP") / "xyz.rar"), n)
# RAR solide avec deux épisodes, anciens noms de volumes si l'outil les accepte
a = video("Dark.S01E01.mkv", "series/Dark/Season 01/Dark.S01E01.mkv")
b = video("Dark.S01E02.mkv", "series/Dark/Season 01/Dark.S01E02.mkv")
old = folder("dark")
run("rar", "a", "-ep", "-s", "-v2m", str(old / "dark.rar"), a, b)
for i, part in enumerate(sorted(old.glob("dark.part*.rar"))):
    part.rename(old / ("dark.rar" if i == 0 else f"dark.r{i - 1:02d}"))
# ZIP avec sous-titre et texte inutile
n = video("Lupin.S02E03.mkv", "series/Lupin/Season 02/Lupin.S02E03.mkv")
(src / "Lupin.S02E03.fr.srt").write_text("bonjour")
expected["series/Lupin/Season 02/Lupin.S02E03.fr.srt"] = hashlib.md5(b"bonjour").hexdigest()
(src / "lisezmoi.txt").write_text("x")
run("7z", "a", str(dl / "lupin.zip"), n, "Lupin.S02E03.fr.srt", "lisezmoi.txt")
# 7z découpé, avec un sous-dossier
n = video("pack/[SubsPlease] Frieren - 12 (1080p).mkv", "animes/Frieren/Season 01/[SubsPlease] Frieren - 12 (1080p).mkv")
run("7z", "a", "-v1m", str(dl / "frieren.7z"), "pack")
# Mot de passe
n = video("Secret.2020.1080p.mkv", None)
run("7z", "a", "-ppass", str(dl / "secret.zip"), n)
run("rar", "a", "-ep", "-hppass", str(dl / "secret.rar"), n)
# Volume manquant au milieu, puis dernier volume manquant
n = video("Manque.2020.1080p.mkv", None, 5)
run("rar", "a", "-ep", "-v2m", str(folder("m1") / "manque.rar"), n)
(dl / "m1/manque.part2.rar").unlink()
run("rar", "a", "-ep", "-v2m", str(folder("m2") / "manque.rar"), n)
sorted((dl / "m2").glob("*.rar"))[-1].unlink()
# Archive sans vidéo, et archive piégée
run("7z", "a", str(dl / "logiciel.zip"), "lisezmoi.txt")
with zipfile.ZipFile(dl / "piege.zip", "w") as z:
    z.writestr("../../../evasion.mkv", os.urandom(2 * 1024 * 1024))

archives = {p.relative_to(media) for p in dl.rglob("*") if p.is_file() and p.suffix != ".mkv"}


def settings(delete):
    (plugins / "configurations/Jellyfin.Plugin.TriAuto.xml").write_text(f"""<?xml version="1.0" encoding="utf-8"?>
<PluginConfiguration>
  <Enabled>true</Enabled>
  <DownloadPaths>/media/dl</DownloadPaths>
  <MoviesPath>/media/films</MoviesPath>
  <SeriesPath>/media/series</SeriesPath>
  <AnimePath>/media/animes</AnimePath>
  <IntervalSeconds>10</IntervalSeconds>
  <StabilitySeconds>10</StabilitySeconds>
  <MinimumSizeMb>1</MinimumSizeMb>
  <ExtractArchives>true</ExtractArchives>
  <DeleteArchives>{str(delete).lower()}</DeleteArchives>
</PluginConfiguration>""", encoding="utf-8")


def missing():
    return [t for t, h in expected.items()
            if not (media / t).is_file() or hashlib.md5((media / t).read_bytes()).hexdigest() != h]


def serve(seconds):
    subprocess.run(["docker", "run", "-d", "--name", "jf", "--user", f"{os.getuid()}:{os.getgid()}",
                    "-v", f"{config}:/config", "-v", f"{base}/cache:/cache", "-v", f"{media}:/media", image], check=True)
    end = time.time() + seconds
    while time.time() < end and missing():
        time.sleep(5)
    time.sleep(30)
    logs = subprocess.run(["docker", "logs", "jf"], capture_output=True, text=True)
    subprocess.run(["docker", "rm", "-f", "jf"], check=True, stdout=subprocess.DEVNULL)
    text = logs.stdout + logs.stderr
    print("\n".join(l for l in text.splitlines() if "Tri Auto" in l or "TriAuto" in l or "[ERR]" in l))
    return text


(base / "cache").mkdir()
errors = []


def check(ok, message):
    print("OK " if ok else "KO ", message)
    if not ok:
        errors.append(message)


settings(False)
log = serve(150)
check(not missing(), f"fichiers rangés et intacts, manquants : {missing()}")
left = {p.relative_to(media) for p in dl.rglob("*") if p.is_file()}
check(archives <= left, f"archives conservées, perdues : {archives - left}")
check(log.count("extraction de /media/dl/lupin.zip") == 1, "une archive n'est extraite qu'une fois")
check(log.count("mot de passe") >= 2, "mots de passe signalés")
check(log.count("/media/dl/m1") >= 1 and log.count("/media/dl/m2") >= 1, "volumes manquants signalés")
check(not list(base.rglob("Manque*")) or not list(media.rglob("Manque*")), "aucun fichier incomplet")
check(not list(media.rglob("*.triauto-tmp")), "aucun fichier temporaire")
check([p.parent.name for p in base.rglob("evasion.mkv")] == ["piege.triauto"], "archive piégée confinée")
check({p.name for p in media.rglob("*.triauto")} == {"piege.triauto"}, "dossiers de travail nettoyés")

# Redémarrage : rien n'est réextrait, puis suppression activée sur une nouvelle archive
n = video("Dark.S01E03.mkv", "series/Dark/Season 01/Dark.S01E03.mkv")
run("rar", "a", "-ep", "-v1m", str(dl / "Dark.S01E03.rar"), n)
settings(True)
log = serve(120)
check(not missing(), f"nouvel épisode rangé, manquants : {missing()}")
check(not list(dl.glob("Dark.S01E03*")), "archive supprimée après extraction")
check("extraction de /media/dl/lupin.zip" not in log, "historique conservé après redémarrage")
check((dl / "m2").exists() and list((dl / "m2").iterdir()), "archive en échec conservée")
sys.exit(1 if errors else 0)
