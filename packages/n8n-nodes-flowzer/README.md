# Flowzer für n8n

Community Node für selbst gehostetes n8n ab 2.48, geprüft mit 2.48.8 und 2.50.20 und der klassischen Ausführungs-Engine (nicht „Engine v2“). Ein n8n-Workflow abonniert einen Auftragstyp aus Flowzer und startet, sobald ein Service-Task dieses Typs wartet. Das Ergebnis geht an den Prozess zurück.

Das Paket ist ein externer Worker nach dem [Worker-Vertrag](../../docs/SERVICE-TASK-WORKER.md). n8n fragt alle fünf Sekunden bei Flowzer nach; Flowzer muss n8n nicht erreichen können.

## Einen Workflow bauen

1. In Flowzer am Service-Task einen Auftragstyp eintragen, zum Beispiel `ticket-beantworten`. Welche Werte n8n bekommt, legen die [Eingaben im Modell](../../docs/SERVICE-TASK-WORKER.md#was-im-auftrag-steht) fest. Ohne Eingaben sind es alle Prozessvariablen.
2. In n8n mit **Flowzer Trigger** beginnen und denselben Typ als **Job Type** eintragen. Die Eingaben stehen unter `{{ $json.variables }}`.
3. Am Ende den Node **Flowzer** anhängen. Er erwartet genau ein Element; mehrere vorher mit **Aggregate** zusammenfassen.
   - **Complete Job** führt den Prozess fort. Alle Felder des eingehenden Elements werden Prozessvariablen. Unter **Variables** lässt sich das einschränken.
   - **Throw BPMN Error** nimmt den Fehlerweg im Modell, zum Beispiel für „Kunde nicht gefunden".
4. Den Workflow veröffentlichen.

Beide Nodes müssen denselben Zugang verwenden. Der Flowzer-Node findet den Auftrag über den Namen des Triggers im Feld **Job**.

## Was bei Fehlern passiert

| Ereignis in n8n | Folge in Flowzer |
|---|---|
| Die Ausführung scheitert oder wird abgebrochen | Ein Versuch ist verbraucht. Bleiben Versuche (Feld „Wiederholungen“ am Service-Task), ist der Auftrag nach 30 Sekunden wieder verfügbar, sonst entsteht eine Störung. Die Fehlermeldung steht am Auftrag. |
| Der Workflow endet ohne den Flowzer-Node | Sofort eine Störung |
| Der Workflow pausiert an einem Wait-Node (ab 65 Sekunden) oder wartet auf eine Freigabe | Sofort eine Störung. Warten und Freigaben gehören ins Flowzer-Modell. |
| n8n stürzt ab | Der Auftrag ist nach höchstens fünf Minuten wieder verfügbar, ohne verbrauchten Versuch. |
| Flowzer ist nicht erreichbar | n8n fragt alle 30 Sekunden weiter und schreibt eine Warnung ins Log. Startet n8n während des Ausfalls neu, wiederholt es die Anmeldung in wachsenden Abständen. |

Solange eine Ausführung läuft, verlängert der Trigger die Sperre. Lange Läufe sind deshalb möglich.

Ein Auftrag kann mehrfach laufen, etwa nach einem Absturz. Schritte mit Außenwirkung sollten das vertragen, zum Beispiel über die Auftrags-ID (`id`) als Idempotenzschlüssel.

**Testen im Editor** holt einen echten Auftrag, und der Flowzer-Node schließt ihn wirklich ab. Ohne Rückmeldung wird der Auftrag nach fünf Minuten wieder frei.

## Zugang einrichten

n8n meldet sich mit einem eigenen technischen Client an (OAuth2 Client Credentials):

1. Im Identity Provider einen vertraulichen Client mit Dienstkonto anlegen. Das Dienstkonto braucht die Zugangs- und die Worker-Rolle, sonst nichts. Das Token muss die API-Audience von Flowzer enthalten.
2. In n8n Zugangsdaten vom Typ **Flowzer OAuth2 API** anlegen: Adresse von Flowzer, Token-Adresse des Identity Providers, Client-ID und Client-Secret. Entra braucht zusätzlich den Scope `<API-ID>/.default`.

Ob der Zugang stimmt, zeigt sich beim Veröffentlichen: Bei 401 stimmt die Anmeldung nicht, bei 403 fehlt dem Dienstkonto eine Rolle.

Die Worker-Rolle gilt für alle Auftragstypen. Wer Workflows mit diesem Zugang bearbeiten darf, kann also jeden Auftrag abholen.

## Installieren

Das Paket ist in keiner npm-Registry veröffentlicht. `npm ci --ignore-scripts && npm pack` erzeugt hier das Archiv. Auf dem n8n-Host als n8n-Benutzer:

```sh
mkdir -p ~/.n8n/nodes && cd ~/.n8n/nodes
npm install --omit=dev --legacy-peer-deps /pfad/flowzer-n8n-nodes-flowzer-<Version>.tgz
```

Danach n8n neu starten. Im Queue Mode das Paket auch auf allen Workern installieren.

## Entwickeln

`npm test` baut das Paket und prüft beide Nodes ohne Netzwerk.
