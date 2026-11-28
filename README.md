# ClipGif

Jednoduchá nativní Windows aplikace (WPF / .NET 10) pro rychlé zkrácení videa, vizuální ořez obrazu (např. odstranění spodního Windows taskbaru) a export do animovaného **GIFu** nebo **MP4**.

## Funkce

- **Import videa:** Přetažením souboru do okna (Drag & Drop) nebo přes dialog **Otevřít video...** (podpora MP4, MKV, MOV, WebM, AVI, WMV, GIF aj.).
- **Časová osa a zkrácení (trim):** Filmový pás miniatur, úchyty začátku a konce klipu, přehrávání ve smyčce a živé scrubování po ose.
- **Vizuální ořez (crop):** Interaktivní rámeček s 8 úchyty přímo nad videem, živý odečet výsledných pixelů a oříznutých okrajů (např. `dole −48 px`) a přepínač **Náhled pouze výřezu**.
- **Export do GIF / MP4:** Volba snímkové frekvence (**10, 15, 20, 24, 30 FPS**), předvolba maximální šířky (**Původní 1:1**, `1280`, `800`, `640`, `480 px`), dvoufázové generování palety přes FFmpeg s průběžným ukazatelem postupu a možností zrušení.

## Klávesové zkratky

- `Mezerník` – Přehrát / Pauza
- `I` – Nastavit začátek výběru na aktuální pozici
- `O` – Nastavit konec výběru na aktuální pozici
- `←` / `→` – Posun o `0,1 s`

## Požadavky

- **Windows 10 / 11**
- **.NET 10 Desktop Runtime** (`Microsoft.WindowsDesktop.App 10.x`)
- **FFmpeg** (`ffmpeg.exe` a `ffprobe.exe` v `PATH`, vedle `ClipGif.exe`, nebo v `C:\ffmpeg\bin`)

## Sestavení ze zdrojového kódu

Vyžaduje **.NET 10 SDK**:

```powershell
dotnet build -c Release
dotnet publish -c Release -o publish
```

## Donate
[Kup mi cookie](https://buymeacoffee.com/blog.davejenej)
