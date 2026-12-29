"""Teste le gestionnaire de téléchargement, le bouton d'accueil et les réglages dans un vrai Jellyfin."""
import hashlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from playwright.sync_api import sync_playwright

image, dlls, shots = sys.argv[1], pathlib.Path(sys.argv[2]), pathlib.Path(sys.argv[3])
shots.mkdir(exist_ok=True)
base = pathlib.Path(tempfile.mkdtemp())
config, media = base / "config", base / "media"
plugins = config / "plugins"
(plugins / "configurations").mkdir(parents=True)
shutil.copytree(dlls, plugins / "TriAuto")
(base / "cache").mkdir()
for d in ("dl", "films", "series", "animes"):
    (media / d).mkdir(parents=True)
KEY = "cle-de-test-123"
(plugins / "configurations/Jellyfin.Plugin.TriAuto.xml").write_text(f"""<?xml version="1.0" encoding="utf-8"?>
<PluginConfiguration>
  <DownloadPaths>/media/dl</DownloadPaths><MoviesPath>/media/films</MoviesPath><SeriesPath>/media/series</SeriesPath>
  <IntervalSeconds>10</IntervalSeconds><StabilitySeconds>10</StabilitySeconds><MinimumSizeMb>1</MinimumSizeMb>
  <OneFichierApiKey>{KEY}</OneFichierApiKey><MaxDownloads>5</MaxDownloads>
</PluginConfiguration>""")

DATA = os.urandom(6 * 1024 * 1024)
MD5 = hashlib.md5(DATA).hexdigest()
hits, api_calls = [], []
site_calls, free_pages, free_posts, expired = [], [], [], set()
PASSWORD = " Mot&de+passe é%"


class Fake(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def html(self, text, code=200, headers=()):
        raw = text.encode()
        self.send_response(code)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        for h in headers:
            self.send_header(*h)
        self.end_headers()
        self.wfile.write(raw)

    def site_user(self):
        m = re.search(r"SID=(\w+)", self.headers.get("Cookie") or "")
        return m and m[1]

    def site(self, form):
        path, _, query = self.path[len("/site"):].partition("?")
        user = self.site_user()
        site_calls.append((path, query, form, user))
        assert "LG=en" in (self.headers.get("Cookie") or "")
        if path == "/login.pl":
            if form is None:
                return self.html('<form><input type="password" name="pass"></form>')
            who = {("premium@test.fr", PASSWORD): "premium", ("gratuit@test.fr", PASSWORD): "gratuit"}.get((form.get("mail"), form.get("pass")))
            if form.get("mail") == "code@test.fr":
                return self.html('Two-factor authentication <input name="otp">')
            if not who:
                return self.html('<div>Invalid username or Password</div><input name="pass">')
            return self.html("", 302, [("Location", "/site/console/"), ("Set-Cookie", f"SID={who}; Path=/")])
        if path == "/console/abo.pl":
            return self.html("<a href='/logout.pl'>x</a>" + ("Your plan, until 2027-08-25" if user == "premium" else "No plan"))
        if query == "supprime00":
            return self.html("<a href='/logout.pl'>x</a>File not found !")
        if user in expired:
            expired.discard(user)
            return self.html("<a href='/login.pl'>Login</a>")
        if user == "premium":
            if query == "direct0000":
                raw = DATA
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Disposition", 'attachment; filename="Dark.S01E07.mkv"')
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                return self.wfile.write(raw)
            return self.html("", 302, [("Location", f"http://127.0.0.1:9999/token/{query}")])
        if query == "attente000":
            return self.html("<a href='/logout.pl'>x</a><span>You must wait 30 minutes</span>")
        if (form or {}).get("adz") == "a&b":
            assert "save" not in form
            free_posts.append(time.time())
            return self.html(f"<a href='/logout.pl'>x</a><a href=\"http://127.0.0.1:9999/token/{query}\" class=\"ok\">Start your download</a>")
        free_pages.append(time.time())
        self.html(f"""<a href='/logout.pl'>x</a><script>var ct = 3;</script><form method="post" action="https://1fichier.com/?{query}">
            <input type="hidden" name="adz" value="a&amp;b"><input type="checkbox" name="save" value="1"></form>""")

    def do_POST(self):
        if self.path.startswith("/site"):
            raw = self.rfile.read(int(self.headers["Content-Length"])).decode()
            return self.site(dict(urllib.parse.parse_qsl(raw, keep_blank_values=True)))
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        api_calls.append((time.time(), self.path, self.headers["Authorization"], body))
        fid = body["url"].split("?")[1]
        code, answer = 403, {"status": "KO", "message": "Resource not found #1"}
        if self.headers["Authorization"] != "Bearer " + KEY:
            answer = {"status": "KO", "message": "Not authenticated #247"}
        elif fid == "flood12345":
            answer = {"status": "KO", "message": "Flood detected: IP Locked #374"}
        elif fid == "motdepasse" and body.get("pass") != "abc":
            answer = {"status": "KO", "message": "Invalid password. Resource not allowed #772"}
        elif fid in ("bonfichier", "motdepasse"):
            code, answer = 200, {"status": "OK", "message": "", "url": f"http://127.0.0.1:9999/token/{fid}"}
        raw = json.dumps(answer).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        if self.path.startswith("/site"):
            return self.site(None)
        hits.append((self.path, self.headers.get("Range"), self.headers.get("Authorization"), self.headers.get("Cookie")))
        if self.path == "/redirige":
            self.send_response(302)
            self.send_header("Location", "/Alien.1979.1080p.mkv")
            self.send_header("Content-Length", "0")
            return self.end_headers()
        if self.path == "/absent":
            self.send_response(404)
            self.send_header("Content-Length", "0")
            return self.end_headers()
        if self.path == "/page":
            self.send_response(200)
            self.send_header("Content-Type", "text/html")
            self.send_header("Content-Length", "2")
            self.end_headers()
            return self.wfile.write(b"hi")
        start = int(re.match(r"bytes=(\d+)-", self.headers["Range"])[1]) if self.headers.get("Range") else 0
        self.send_response(206 if start else 200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("ETag", '"v1"')
        self.send_header("Content-Length", str(len(DATA) - start))
        if start:
            self.send_header("Content-Range", f"bytes {start}-{len(DATA) - 1}/{len(DATA)}")
        names = {"/token/bonfichier": "Dark.S01E04.mkv", "/token/motdepasse": "Dark.S01E05.mkv", "/token/premium001": "Dark.S01E06.mkv", "/token/gratuit001": "Dark.S01E08.mkv",
                 "/token/gratuit002": "Dark.S01E09.mkv", "/token/expire0001": "Dark.S01E10.mkv", "/piege": "../../../evasion.bin"}
        if self.path in names:
            self.send_header("Content-Disposition", f'attachment; filename="{names[self.path]}"')
        self.end_headers()
        try:
            if self.path == "/Dune.2021.1080p.mkv" and not start:
                self.wfile.write(DATA[: 2 * 1024 * 1024])   # coupure en plein milieu
                self.wfile.flush()
                self.connection.shutdown(2)
                self.close_connection = True
                return
            step = 128 * 1024 if self.path.startswith("/lent") else len(DATA)
            for i in range(start, len(DATA), step):
                self.wfile.write(DATA[i:i + step])
                if step < len(DATA):
                    time.sleep(0.5)
        except OSError:
            self.close_connection = True


server = ThreadingHTTPServer(("127.0.0.1", 9999), Fake)
threading.Thread(target=server.serve_forever, daemon=True).start()
errors = []


def check(ok, message):
    print("OK " if ok else "KO ", message, flush=True)
    if not ok:
        errors.append(message)


URL = "http://127.0.0.1:8096"
PLUGIN = "/Plugins/6f0f7a523c1e4c0b9a558d2b7e41c9d3/Configuration"
CLIENT = 'MediaBrowser Client="test", Device="test", DeviceId="test", Version="1"'
token = None


def api(method, path, data=None, auth=True):
    header = CLIENT + (f', Token="{token}"' if token and auth else "")
    req = urllib.request.Request(URL + path, method=method, data=None if data is None else json.dumps(data).encode(),
                                 headers={"Authorization": header, "Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=20) as r:
        raw = r.read()
    try:
        return json.loads(raw)
    except ValueError:
        return raw


def code(*a, **k):
    try:
        api(*a, **k)
        return 200
    except urllib.error.HTTPError as e:
        return e.code


def wait(test, seconds=60):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if test():
                return True
        except (OSError, urllib.error.URLError):
            pass
        time.sleep(1)
    return False


def items():
    return {d["Name"]: d for d in api("GET", "/TriAuto/Downloads")}


def md5(p):
    p = media / p
    return p.is_file() and hashlib.md5(p.read_bytes()).hexdigest() == MD5


def start():
    subprocess.run(["docker", "run", "-d", "--name", "jf", "--network", "host", "--user", f"{os.getuid()}:{os.getgid()}",
                    "-e", "TRIAUTO_1FICHIER_API=http://127.0.0.1:9999/v1",
                    "-e", "TRIAUTO_1FICHIER_SITE=http://127.0.0.1:9999/site",
                    "-v", f"{config}:/config", "-v", f"{base}/cache:/cache", "-v", f"{media}:/media", image], check=True)


def account(mail, password, key=""):
    c = api("GET", PLUGIN)
    c.update(OneFichierEmail=mail, OneFichierPassword=password, OneFichierApiKey=key)
    api("POST", PLUGIN, c)


def add(*ids):
    api("POST", "/TriAuto/Downloads", {"Links": " ".join("https://1fichier.com/?" + i for i in ids)})


def message(ident):
    return next(((d["Status"], d["Message"]) for d in api("GET", "/TriAuto/Downloads") if ident in d["Name"]), ("", ""))


def test():
    return api("POST", "/TriAuto/OneFichier/Test")["Message"]


def login_tests():
    api("POST", "/TriAuto/Downloads/ClearDone")
    ep = "series/Dark/Season 01/Dark.S01E%02d.mkv"
    account("premium@test.fr", "faux")
    add("refus00001", "refus00002", "refus00003")
    check(wait(lambda: all(message(f"refus0000{n}")[0] == "Failed" for n in (1, 2, 3)), 40), "connexion : mauvais mot de passe signalé")
    check("refusé" in message("refus00001")[1], message("refus00001")[1])
    check(sum(1 for c in site_calls if c[0] == "/login.pl" and c[2] and c[2].get("pass") == "faux") == 1, "connexion : une seule tentative refusée pour trois liens")
    account("code@test.fr", PASSWORD)
    check("code de validation" in test(), "connexion : double validation expliquée")
    account("premium@test.fr", PASSWORD)
    text = test()
    check("25/08/2027" in text, f"connexion : {text}")
    add("premium001", "direct0000", "supprime00")
    check(wait(lambda: md5(ep % 6) and md5(ep % 7), 90), "connexion : fichiers d'abonné téléchargés et triés")
    check(wait(lambda: "supprimé" in message("supprime00")[1], 20), "connexion : fichier supprimé signalé")
    expired.add("premium")
    before = sum(1 for c in site_calls if c[0] == "/login.pl" and c[2])
    add("expire0001")
    check(wait(lambda: md5(ep % 10), 60), "connexion : session expirée renouvelée")
    check(sum(1 for c in site_calls if c[0] == "/login.pl" and c[2]) == before + 1, "connexion : une seule reconnexion")
    account("gratuit@test.fr", PASSWORD)
    text = test()
    check("Aucun abonnement" in text, f"connexion : {text}")
    add("gratuit001", "gratuit002", "attente000")
    check(wait(lambda: md5(ep % 8) and md5(ep % 9), 120), "compte gratuit : fichiers téléchargés et triés")
    check(len(free_posts) == 2 and all(p - g >= 3 for g, p in zip(free_pages, free_posts)), "compte gratuit : compte à rebours respecté")
    check(wait(lambda: message("attente000")[0] == "Queued" and "Délai" in message("attente000")[1], 30), f"compte gratuit : {message('attente000')}")
    check(PASSWORD.strip() not in json.dumps(api("GET", "/TriAuto/Downloads"), ensure_ascii=False), "mot de passe absent de la liste")
    token_hits = [h for h in hits if h[0].startswith("/token/")]
    check(token_hits and not any(h[3] for h in token_hits), "session jamais envoyée au serveur de fichiers")


def ui():
    with sync_playwright() as p:
        browser = p.chromium.launch()
        for size, label in (((1280, 800), "ordinateur"), ((390, 844), "telephone")):
            page = browser.new_page(viewport={"width": size[0], "height": size[1]}, locale="fr-FR")
            page.on("pageerror", lambda e: print("erreur page :", str(e)[:200]))
            page.goto(URL + "/web/")
            page.wait_for_timeout(5000)
            page.screenshot(path=shots / f"{label}-0-connexion.png")
            if page.locator("#txtManualName").count() and not page.locator("#txtManualName").is_visible():
                page.locator(".btnManual").click()
            page.fill("#txtManualName", "admin")
            page.fill("#txtManualPassword", "motdepasse-test")
            page.locator(".manualLoginForm button[type=submit]").click()
            button = page.locator("#triAutoHomeButton")
            try:
                button.wait_for(state="visible", timeout=20000)
                check(True, f"bouton d'accueil visible ({label})")
            except Exception:
                check(False, f"bouton d'accueil visible ({label})")
                print(page.evaluate("[...document.querySelectorAll('header,.skinHeader,.MuiToolbar-root')].map(e=>e.outerHTML.slice(0,1500)).join('\\n---\\n')"))
            page.wait_for_timeout(2000)
            page.screenshot(path=shots / f"{label}-1-accueil.png")
            if not button.count():
                continue
            print(page.evaluate("""() => { const b = document.querySelector('#triAutoHomeButton');
                return JSON.stringify([...b.parentNode.children].filter(e => e.getClientRects().length).map(e => {
                  const r = e.getBoundingClientRect(); return [e.id || e.className.slice(0, 60), Math.round(r.left), Math.round(r.top), Math.round(r.width), Math.round(r.height)]; })); }"""))
            check(page.evaluate("""() => { const b = document.querySelector('#triAutoHomeButton'), r = b.getBoundingClientRect();
                const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
                const i = b.firstChild.getBoundingClientRect();
                return r.left >= 0 && r.right <= innerWidth && r.top >= 0 && r.width >= 30 && b.contains(hit) && i.width > 10 && i.width < 40
                  && [...b.parentNode.children].every(e => { const o = e.getBoundingClientRect(); return e === b || !o.width || o.right <= r.left + 1 || o.left >= r.right - 1; }); }"""), f"bouton entier, cliquable, sans chevauchement ({label})")
            button.click()
            page.locator("#TriAutoDownloadsPage .taItem").first.wait_for(timeout=20000)
            check(page.locator("#triAutoHomeButton").count() <= 1, "un seul bouton")
            page.wait_for_timeout(1500)
            page.screenshot(path=shots / f"{label}-2-telechargements.png", full_page=True)
            check(page.evaluate("document.documentElement.scrollWidth <= innerWidth + 1"), f"pas de débordement ({label})")
            link = f"http://127.0.0.1:9999/{label}.bin"
            page.fill("#taLinks", link)
            page.locator("#taAddForm button[type=submit]").click()
            check(wait(lambda: f"{label}.bin" in items(), 15), f"ajout de lien depuis la page ({label})")
            page.locator("#taSettings").click()
            page.locator("#taMovies").wait_for(state="visible", timeout=20000)
            page.wait_for_timeout(2000)
            check(page.input_value("#taMovies") == "/media/films", f"réglages chargés ({label})")
            page.fill("#taMax", "4")
            if label == "telephone":
                page.fill("#taApiKey", "")
                page.fill("#taOfMail", "premium@test.fr")
                page.fill("#taOfPass", PASSWORD)
                page.locator("#taOfTest").click()
                try:
                    page.get_by_text("Connexion réussie").first.wait_for(timeout=20000)
                    check(True, "bouton de test de connexion")
                except Exception:
                    check(False, "bouton de test de connexion")
                page.keyboard.press("Escape")
                page.locator(".dialogContainer button, .MuiDialog-root button").first.click(timeout=5000) if page.locator(".dialogContainer button, .MuiDialog-root button").count() else None
                page.wait_for_timeout(1000)
            page.screenshot(path=shots / f"{label}-3-reglages.png", full_page=True)
            if label == "ordinateur":
                page.locator("[data-target=taUnknown]").click()
                dialog = page.locator(".directoryPicker, .formDialog").last
                dialog.wait_for(timeout=10000)
                page.wait_for_timeout(1500)
                page.screenshot(path=shots / "ordinateur-4-dossiers.png")
                field = page.locator("#txtDirectoryPickerPath")
                field.fill("/media/animes")
                field.press("Enter")
                check(wait(lambda: page.input_value("#taUnknown") == "/media/animes", 10), "sélecteur de dossiers")
                field.wait_for(state="hidden", timeout=10000)
                page.fill("#taUnknown", "")
            page.locator("#TriAutoForm button[type=submit]").click()
            page.wait_for_timeout(2500)
            page.close()
        browser.close()
    saved = api("GET", "/Plugins/6f0f7a523c1e4c0b9a558d2b7e41c9d3/Configuration")
    check(saved["MaxDownloads"] == 4 and saved["OneFichierPassword"] == PASSWORD and saved["MoviesPath"] == "/media/films", "réglages enregistrés")


log = ""
try:
    start()
    check(wait(lambda: api("GET", "/System/Info/Public"), 120), "Jellyfin démarre")
    time.sleep(5)
    check(wait(lambda: code("GET", "/Startup/User") == 200, 60), "assistant prêt")
    api("POST", "/Startup/Configuration", {"UICulture": "fr", "MetadataCountryCode": "FR", "PreferredMetadataLanguage": "fr"})
    api("GET", "/Startup/User")
    api("POST", "/Startup/User", {"Name": "admin", "Password": "motdepasse-test"})
    api("POST", "/Startup/Complete")
    token = api("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": "motdepasse-test"})["AccessToken"]

    check(code("GET", "/TriAuto/Downloads", auth=False) == 401, "liste refusée sans connexion")
    admin, simple = token, api("POST", "/Users/New", {"Name": "simple", "Password": "simple-test"})
    token = api("POST", "/Users/AuthenticateByName", {"Username": "simple", "Pw": "simple-test"})["AccessToken"]
    check(code("GET", "/TriAuto/Downloads") == 403 and code("POST", "/TriAuto/Downloads", {"Links": "http://x.test/a"}) == 403, "refusé à un utilisateur ordinaire")
    token = admin

    r = api("POST", "/TriAuto/Downloads", {"Links": "\n".join([
        "voici : http://127.0.0.1:9999/Dune.2021.1080p.mkv", "http://127.0.0.1:9999/redirige",
        "http://127.0.0.1:9999/page", "http://127.0.0.1:9999/absent", "http://127.0.0.1:9999/piege",
        "http://127.0.0.1:9999/Dune.2021.1080p.mkv", "file:///etc/passwd"])})
    check(r["Added"] == 5, f"5 liens valides, doublon et file:// ignorés ({r})")
    check(wait(lambda: md5("films/Dune (2021)/Dune.2021.1080p.mkv"), 90), "coupure reprise, fichier intact et trié")
    check(any(h[0].startswith("/Dune") and h[1] for h in hits), "reprise avec Range, sans tout retélécharger")
    check(wait(lambda: md5("films/Alien (1979)/Alien.1979.1080p.mkv"), 60), "redirection suivie, film trié")
    state = items()
    check(state["page"]["Status"] == "Failed" and "page web" in state["page"]["Message"], "page web refusée")
    check(state["absent"]["Status"] == "Failed" and "introuvable" in state["absent"]["Message"], "lien mort signalé")
    check([str(p.relative_to(base)) for p in base.rglob("evasion.bin")] == ["media/dl/evasion.bin"], "nom piégé confiné")

    api("POST", "/TriAuto/Downloads", {"Links": "https://1fichier.com/?bonfichier&af=42 https://1fichier.com/?flood12345 https://1fichier.com/?inconnu999 https://1fichier.com/dir/abcdef"})
    api("POST", "/TriAuto/Downloads", {"Links": "https://1fichier.com/?motdepasse", "Password": "abc", "Package": "../Dark S01"})
    check(wait(lambda: md5("series/Dark/Season 01/Dark.S01E04.mkv") and md5("series/Dark/Season 01/Dark.S01E05.mkv"), 90), "1fichier : fichiers téléchargés et triés")
    messages = {d["Name"]: (d["Status"], d["Message"]) for d in api("GET", "/TriAuto/Downloads") if "1fichier" in d["Host"]}
    print(messages)
    check(any(s == "Queued" and "patienter" in m for s, m in messages.values()), "1fichier : attente respectée")
    check(any(s == "Failed" and "supprimé" in m for s, m in messages.values()), "1fichier : fichier supprimé signalé")
    check(any(s == "Failed" and "dossiers" in m for s, m in messages.values()), "1fichier : dossier partagé signalé")
    check(all(c[3]["url"].startswith("https://1fichier.com/?") and "&" not in c[3]["url"] for c in api_calls), "1fichier : lien nettoyé")
    gaps = [b[0] - a[0] for a, b in zip(api_calls, api_calls[1:])]
    check(min(gaps) > 2.5, f"1fichier : appels espacés ({min(gaps):.1f} s)")
    check(not any(h[2] for h in hits), "clé API jamais envoyée au serveur de fichiers")

    api("POST", "/TriAuto/Downloads", {"Links": "http://127.0.0.1:9999/lent.bin"})
    check(wait(lambda: items()["lent.bin"]["Received"] > 300000, 20), "progression visible")
    ident = items()["lent.bin"]["Id"]
    api("POST", f"/TriAuto/Downloads/{ident}/Pause")
    time.sleep(3)
    a = items()["lent.bin"]["Received"]
    time.sleep(3)
    check(items()["lent.bin"]["Status"] == "Paused" and items()["lent.bin"]["Received"] == a, "pause")
    api("POST", f"/TriAuto/Downloads/{ident}/Resume")
    check(wait(lambda: items()["lent.bin"]["Received"] > a + 200000, 20), "reprise après pause")

    log += subprocess.run(["docker", "logs", "jf"], capture_output=True, text=True).stdout
    subprocess.run(["docker", "restart", "-t", "20", "jf"], check=True)
    check(wait(lambda: items().get("lent.bin", {}).get("Received", 0) > a, 90), "reprise après redémarrage de Jellyfin")
    ui()
    login_tests()
    api("POST", "/TriAuto/Downloads", {"Links": "http://127.0.0.1:9999/lent2.bin"})
    wait(lambda: items()["lent2.bin"]["Received"] > 0, 20)
    ident = items()["lent2.bin"]["Id"]
    check(len(list(media.rglob(f"*{ident}*"))) == 1, "fichier partiel pendant le téléchargement")
    api("DELETE", f"/TriAuto/Downloads/{ident}")
    time.sleep(3)
    check("lent2.bin" not in items(), "suppression pendant le téléchargement")
    check(not list(media.rglob(f"*{ident}*")), "aucun fichier partiel laissé")
finally:
    out = subprocess.run(["docker", "logs", "jf"], capture_output=True, text=True)
    log += out.stdout + out.stderr
    subprocess.run(["docker", "rm", "-f", "jf"], stdout=subprocess.DEVNULL)
    print("\n".join(l[:300] for l in log.splitlines() if "Tri Auto" in l or "TriAuto" in l or "[ERR]" in l))
check(KEY not in log and PASSWORD.strip() not in log, "clé API et mot de passe absents des logs")
lines, guilty = log.splitlines(), []
for n, line in enumerate(lines):
    if "[ERR]" in line:
        block = [line]
        for following in lines[n + 1:n + 40]:
            if re.match(r"\[\d\d:\d\d", following):
                break
            block.append(following)
        print("trace :", " | ".join(x.strip()[:160] for x in block[:9]))
        if any("Jellyfin.Plugin.TriAuto" in x for x in block):
            guilty.append(line)
check(not guilty, f"aucune erreur du serveur causée par l'extension : {guilty}")
sys.exit(1 if errors else 0)
