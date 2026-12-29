"""Crée les zips d'installation et ajoute la version au catalogue manifest.json."""
import datetime
import hashlib
import json
import os
import pathlib
import zipfile

DLL = "Jellyfin.Plugin.TriAuto.dll"
REPO = os.environ["GITHUB_REPOSITORY"]
base = pathlib.Path("VERSION").read_text().strip()
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

# Le numéro final distingue les deux compilations. Celui de Jellyfin 12 doit rester
# le plus grand, car Jellyfin installe la version compatible la plus élevée.
builds = [("net10.0", f"{base}.12", "12.0.0.0"), ("net9.0", f"{base}.10", "10.11.0.0")]

entries = []
pathlib.Path("release").mkdir(exist_ok=True)
for tfm, version, abi in builds:
    archive = pathlib.Path("release") / f"triauto_{version}.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
        for name in (DLL, "SharpCompress.dll"):
            z.write(pathlib.Path("dist") / tfm / name, name)
    entries.append({
        "version": version,
        "changelog": f"https://github.com/{REPO}/releases/tag/v{base}",
        "targetAbi": abi,
        "sourceUrl": f"https://github.com/{REPO}/releases/download/v{base}/{archive.name}",
        "checksum": hashlib.md5(archive.read_bytes()).hexdigest(),
        "timestamp": now,
    })

path = pathlib.Path("manifest.json")
old = json.loads(path.read_text(encoding="utf-8"))[0]["versions"] if path.exists() else []
new = {e["version"] for e in entries}
manifest = [{
    "guid": "6f0f7a52-3c1e-4c0b-9a55-8d2b7e41c9d3",
    "name": "Tri Auto",
    "overview": "Range automatiquement les téléchargements",
    "description": "Surveille des dossiers de téléchargement et range films, séries et animes dans les bons dossiers.",
    "owner": REPO.split("/")[0],
    "category": "General",
    "versions": entries + [v for v in old if v["version"] not in new],
}]
path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
