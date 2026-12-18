# HomeCinema

Bibliotheek voor speelfilms en series. Blazor Server op .NET 11, SQLite, The Movie Database.

De bestanden blijven op schijf, standaard in `Z:\Speelfilms`. Tijdens het scannen opent HomeCinema elk videobestand en leest EXIF, QuickTime- of Matroska-tags uit dat bestand. Mapnaam, bestandstype en bestandsnaam vullen aan wat er niet in de metadata staat. Daarna zoekt de app film of serie, afbeelding, genre, score, jaar, kijkwijzer, plot en tags op.

## Starten

```bash
dotnet run --project src/HomeCinema
```

De app draait op http://localhost:7001. De database is `homecinema.db` naast de werkmap.

## The Movie Database

Het lees-token hoort niet in de repository. Zet het alleen op je eigen machine:

```bash
set Tmdb__ReadToken=plak-hier-het-token
dotnet run --project src/HomeCinema
```

Op PowerShell: `$env:Tmdb__ReadToken = "plak-hier-het-token"`.

`appsettings.json` houdt `Tmdb:ReadToken` leeg. Staat het token ergens publiek, maak dan een nieuw token aan in je TMDB-account en gebruik dat.

Via **TMDB-limiet** in de navigatie kun je de daglimiet, het maximale aanvraagtempo per 10 seconden en retries na HTTP 429 aanpassen. De instellingen worden in de lokale SQLite-database bewaard en gelden direct. De pagina toont het resterende dagbudget, de actuele 10-secondenruimte en het dagelijkse gebruik van de afgelopen 14 dagen. Dagtotalen tellen ook retries mee; een daglimiet van `0` schakelt de daglimiet uit.

## Zoeken in de bibliotheek

Op de bibliotheekpagina zoek je lokaal op titel, oorspronkelijke titel of afleveringsnaam en filter je op jaar, genre, waarderingsscore, leeftijdsclassificatie, type en filmsoort. Het leeftijdsfilter toont titels met een bekende Nederlandse classificatie die niet hoger is dan de gekozen leeftijd. Titels zonder bekende Nederlandse classificatie worden daarbij uitgesloten. De exacte classificatiefilter toont ook buitenlandse classificaties, met het bijbehorende land. Controleer zelf of de inhoud geschikt is: een leeftijdsclassificatie is geen garantie. Bij afleveringen worden jaar, genre, score en classificatie van de serie gebruikt. Animatie wordt herkend aan het opgeslagen genre; stop-motion aan opgeslagen tags. Ontbrekende metadata kan ervoor zorgen dat titels niet bij een filter verschijnen. Zoeken zelf doet geen aanvraag aan TMDB.

## Scannen

1. Open Scannen.
2. Laat de map op `Z:\Speelfilms` staan, of wijs een andere map aan.
3. Start de scan. Per bestand zie je of er EXIF uit het bestand kwam.
4. Kies de juiste TMDB-titel en zet de selectie in de bibliotheek. Is een voorgestelde titel onjuist, kies dan **Andere titel zoeken** om met een andere zoekterm en eventueel een jaar opnieuw te zoeken op de pagina Niet gevonden.

Op **Niet gevonden** kun je na afloop van de scan een titel met **Zet in backlog** bewaren, ook als handmatig zoeken geen resultaat oplevert. De bestanden en zoektermen blijven na herstart bewaard. Open **Backlog** om zoektermen te wijzigen, opnieuw bij TMDB te zoeken en een treffer in de bibliotheek te zetten. Verwijder je een item uit de backlog, dan kunnen de bestanden bij een volgende scan opnieuw verschijnen; de bestanden op schijf blijven staan.

Een volgende scan slaat bestanden over die op hetzelfde pad al aan de bibliotheek of aan de backlog gekoppeld zijn. Nog niet opgeslagen bestanden en nieuwe afleveringen worden wel opnieuw aangeboden. Ook gewijzigde bestanden op hetzelfde gekoppelde pad worden overgeslagen; verwijder de titel eerst uit de bibliotheek om die opnieuw te scannen.

Ondersteunde video: mkv, mp4, avi, m4v, wmv, mov, ts, m2ts, mpg, mpeg, webm, iso, vob, m2v, flv, divx. Samples en trailers worden overgeslagen. MKV heeft vaak geen EXIF; dan blijven map en bestandsnaam leidend. JPEG-EXIF, QuickTime (`©nam`, `©day`) en Matroska-tags (`TITLE`, `DATE`, `COMMENT`) worden wel uit het bestand gelezen.
