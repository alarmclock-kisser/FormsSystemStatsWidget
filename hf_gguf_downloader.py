#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
HF GGUF Downloader - interaktives CLI-Tool
Lädt ein EINZELNES Model-file (direkte .gguf-Datei) aus einem
Hugging-Face-Repo herunter - kein ganzes Repo, kein snapshot.

Funktionen:
  - Optionale Abfrage eines Hugging-Face-Tokens (Read-Token)
    für private/gated Modelle - einfach aus dem Browser kopieren
  - Download mit Fortschrittsbalken, Resume bei Unterbrechung
  - Zielordner frei wählbar (Default: aktuelles Verzeichnis)
  - Prüft freien Speicher vorher

Abhängigkeit: huggingface_hub  (die .bat installiert sie automatisch)
"""

import os
import sys
import shutil

# Windows-Konsole ist oft cp1252 - UTF-8 erzwingen, sonst crasht der Balken
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

# ------------------------------------------------------------------
# Abhängigkeit sicherstellen
# ------------------------------------------------------------------
try:
    from huggingface_hub import hf_hub_download
except ImportError:
    print("\n[FEHLER] Python-Paket 'huggingface_hub' ist nicht installiert.")
    print("Bitte ausführen:  pip install -U huggingface_hub")
    print("Oder die hf_gguf_downloader.bat starten - die installiert es automatisch.\n")
    sys.exit(1)

HF_TOKEN_HELP = """
----------------------------------------------------------------------
 Hugging Face Token (optional)
----------------------------------------------------------------------
 Token holen:
   1. https://huggingface.co/settings/tokens  im Browser öffnen
   2. 'New token' klicken
   3. Rolle 'Read' auswählen  (reicht zum Downloaden)
   4. Token erstellen und mit Ctrl+C aus der Zeile kopieren
      (sieht aus wie:  hf_xxxxxxxxxxxxxxxxxxxxxxxxx )

 Wofür braucht man den?
   - Öffentliche Modelle:  NICHT nötig (einfach Enter drücken)
   - Private/gated Modelle: PFLICHT (z. B. viele Meta-/Llama-Repos)
----------------------------------------------------------------------
"""


def ask_token():
    """Optionale Token-Abfrage. Gibt None zurück, wenn kein Token."""
    # Erst: vorhandene Umgebungsvariable / HF-CLI-Login nutzen?
    env_token = os.environ.get("HF_TOKEN")
    if env_token:
        print(f"\n[Gefunden] HF_TOKEN-Umgebungsvariable gesetzt (hf_...{env_token[-6:]}).")
        if ask_yes_no("Diesen Token verwenden?", True):
            return env_token.strip()

    print(HF_TOKEN_HELP)
    try:
        token = input("HF-Token eingeben (leer = kein Token, nur öffentliche Repos): ").strip()
    except (EOFError, KeyboardInterrupt):
        return None
    return token if token else None


def ask_yes_no(frage, default=True):
    """Ja/No-Frage mit Default."""
    suffix = " [J/n] " if default else " [j/N] "
    while True:
        antwort = input(frage + suffix).strip().lower()
        if not antwort:
            return default
        if antwort in ("j", "ja", "y", "yes"):
            return True
        if antwort in ("n", "nein", "no"):
            return False
        print("  Bitte nur 'j' oder 'n' eingeben.")


def free_gb(path):
    """Freien Speicher des Laufs zurückgeben (GB)."""
    try:
        total, used, free = shutil.disk_usage(path)
        return free / (1024 ** 3)
    except OSError:
        return None


def human(size_bytes):
    """Bytes lesbare Format."""
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if size_bytes < 1024:
            return f"{size_bytes:.2f} {unit}"
        size_bytes /= 1024
    return f"{size_bytes:.2f} PB"


class GGUFProgressBar:
    """Minimaler tqdm-Ersatz für hf_hub_download(tqdm_class=...).

    huggingface_hub erzeugt die Instanz mit Keyword-Argumenten wie
    total, unit, unit_scale, desc, disable und ruft update(n) auf.
    """

    def __init__(self, *args, **kwargs):
        self.total = kwargs.get("total") or 0
        self.unit_scale = kwargs.get("unit_scale", False)
        self.disable = kwargs.get("disable", False)
        self.n = 0
        if not self.disable:
            self._draw()

    def _scale(self, value):
        # unit_scale: huggingface_hub liefert Bytes; wir zeigen MB/GB
        if self.unit_scale:
            for unit in ("B", "KB", "MB", "GB"):
                if value < 1024:
                    return f"{value:.2f} {unit}"
                value /= 1024
            return f"{value:.2f} TB"
        return f"{value:.0f}"

    def _draw(self):
        if self.disable:
            return
        if self.total and self.total > 0:
            pct = self.n / self.total * 100
            bar_len = 40
            filled = int(bar_len * self.n / self.total)
            bar = "█" * filled + "░" * (bar_len - filled)
            line = (f"\r  [{bar}] {pct:5.1f}%  "
                    f"({self._scale(self.n)} / {self._scale(self.total)})")
        else:
            line = f"\r  geladen: {self._scale(self.n)}"
        sys.stdout.write(line)
        sys.stdout.flush()

    def update(self, n=1):
        self.n += n
        self._draw()

    def set_postfix(self, *args, **kwargs):  # Kompatibilität
        pass

    def close(self):
        if not self.disable:
            sys.stdout.write("\n")
            sys.stdout.flush()

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()
        return False


def main():
    print("=" * 70)
    print("  HF GGUF Downloader  -  einzelne Model-Datei aus Hugging Face")
    print("=" * 70)

    # ---- 1. Token (optional) ----
    token = ask_token()
    if token:
        os.environ["HF_TOKEN"] = token  # huggingface_hub nutzt das automatisch

    # ---- 2. Repo + Datei + Zielordner ----
    print("\n----------------------------------------------------------------------")
    print(" Beispiel-Zeile aus der Browser-Adresse eines Model-files:")
    print(" https://huggingface.co/meta-models/Muse-Glimmer-1.5-30B-GGUF/")
    print("   resolve/main/Muse-Glimmer-1.5-30B-Q4_K_M.gguf")
    print(" ---------------------------------------------------------------------")
    print(" Repo-ID      = meta-models/Muse-Glimmer-1.5-30B-GGUF")
    print(" Dateiname    = Muse-Glimmer-1.5-30B-Q4_K_M.gguf")
    print(" ---------------------------------------------------------------------\n")

    while True:
        repo_id = input("Repo-ID (z. B. meta-models/Muse-Glimmer-1.5-30B-GGUF): ").strip()
        if repo_id:
            break
        print("  Repo-ID darf nicht leer sein.")

    datei_name = input("Dateiname der GGUF-Datei (z. B. Muse-Glimmer-1.5-30B-Q4_K_M.gguf): ").strip()
    if not datei_name:
        print("  Dateiname darf nicht leer sein.")
        sys.exit(1)

    ziel_ordner = input(f"Zielordner [Enter = {os.getcwd()}]: ").strip()
    if not ziel_ordner:
        ziel_ordner = os.getcwd()
    ziel_ordner = os.path.abspath(os.path.expanduser(ziel_ordner))
    os.makedirs(ziel_ordner, exist_ok=True)

    # ---- 3. Vor dem Download: freien Platz prüfen ----
    frei = free_gb(ziel_ordner)
    if frei is not None:
        print(f"\n[Ziel]    {ziel_ordner}")
        print(f"[Frei]    {frei:.1f} GB verfügbar auf diesem Lauf")
        # Grobe Schätzung: die meisten GGUFs sind 5-25 GB
        if frei < 10:
            print("\n[ACHTUNG] Sehr wenig freier Speicher (<10 GB).")
            if not ask_yes_no("Trotzdem fortfahren?", False):
                sys.exit(0)

    # ---- 4. Download ----
    print(f"\n[Lädt]  {repo_id}  ::  {datei_name}")
    print("(Unterbrochene Downloads setzen sich beim nächsten Lauf fort.)\n")

    try:
        pfad = hf_hub_download(
            repo_id=repo_id,
            filename=datei_name,
            local_dir=ziel_ordner,
            token=token if token else None,
            tqdm_class=GGUFProgressBar,
        )
    except KeyboardInterrupt:
        print("\n\n[Abbruch] Strg+C - Teildatei bleibt im Cache, Download kann fortgesetzt werden.")
        sys.exit(1)
    except Exception as e:
        msg = str(e)
        print(f"\n[FEHLER beim Download]\n{e}")
        if "401" in msg or "403" in msg or "gated" in msg.lower():
            print("\n→ Sieht nach gated/privatem Repo aus.")
            print("→ Token mit Rolle 'Read' (oder 'fine-grained' mit")
            print("  'Request access to gated repos') auf")
            print("  https://huggingface.co/settings/tokens  erzeugen und neu versuchen.")
        sys.exit(1)

    # ---- 5. Ergebnis ----
    groesse = os.path.getsize(pfad)
    print(f"\n[OK]   Download fertig: {pfad}")
    print(f"[Größe] {human(groesse)}")

    if ask_yes_no("\nDatei in die Zwischenablage kopieren (Pfad)?", True):
        try:
            import subprocess
            subprocess.run(["clip"], input=pfad.encode("utf-16"), check=True)
            print("[OK]   Pfad liegt in der Zwischenablage.")
        except Exception:
            print("[Hinweis] Zwischenablage nicht verfügbar - Pfad manuell kopieren.")

    print("\nFertig. Viel Spaß mit dem Modell!\n")


if __name__ == "__main__":
    main()
