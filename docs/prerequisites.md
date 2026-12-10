# LaunderingLens: Prerequisites

What you need before building or running anything.

## 1. Tools

| Tool | Why | Status |
|---|---|---|
| Windows + WSL 2 | Runs Docker | Installed |
| Docker (inside WSL) | Runs Postgres and, later, RabbitMQ | Installed |
| .NET 9 SDK | Loader tool and services | Installed |
| Ollama (Docker container) | Local AI for testing; model `qwen2.5:7b` | Later |
| Azure OpenAI (optional) | Stronger AI model when needed | Later |

## 2. Data (downloaded once, stored in `data\raw`)

### IBM AML synthetic data: HI-Small
- Source: Kaggle → "IBM Transactions for Anti Money Laundering (AML)" (sign-in required). Licence CDLA-Sharing-1.0.
- In the Data Explorer, open each file and click the ⤓ icon in the file box header. Don't use the big Download button: it downloads everything.
- If a file opens as a page of text, press Ctrl+S and save it with the same name.

| File | Size | Contents |
|---|---|---|
| `data\raw\ibm\HI-Small_Trans.csv` | 454 MB | ~5M transfers, `Is Laundering` flag |
| `data\raw\ibm\HI-Small_Patterns.txt` | 0.3 MB | 370 laundering cases with type |
| `data\raw\ibm\HI-Small_accounts.csv` | 32 MB | Account → owner |

### OFAC sanctions list (SDN)
- Source: https://sanctionslist.ofac.treas.gov/Home/SdnList (no sign-in). Click Download on the rows below.

| File | Size | Contents |
|---|---|---|
| `data\raw\ofac\sdn.csv` | 5.6 MB | Sanctioned names |
| `data\raw\ofac\alt.csv` | 1.0 MB | Other names they're known by |
| `data\raw\ofac\add.csv` | 1.6 MB | Addresses and countries |

The OFAC files have no header row, `-0-` means empty, and the three files are linked by ID.

## 3. Database (Postgres in Docker)

Login details are kept in `LaunderingLens\.env` (user, password, database).
**Never commit `.env`.**

Create and start the database (one time):
```powershell
wsl docker run -d --name launderinglens-db --env-file "/mnt/c/Personal data/Current data/Code/LaunderingLens/.env" -p 5433:5432 -v launderinglens-pgdata:/var/lib/postgresql/data --restart unless-stopped postgres:17
```

Check it's running:
```powershell
wsl docker exec launderinglens-db pg_isready -U lens -d launderinglens
```

| Setting | Value |
|---|---|
| Container | `launderinglens-db` |
| Image | `postgres:17` |
| Port (Windows) | `5433` |
| Data volume | `launderinglens-pgdata` (survives restarts) |
| Database / user | `launderinglens` / `lens` |

Everyday commands:
```powershell
wsl docker stop launderinglens-db
wsl docker start launderinglens-db
```

## 4. Load the data (one time, ~1 minute)

With the database running:
```powershell
cd "C:\Personal data\Current data\Code\LaunderingLens"
dotnet run --project tools\Loader
```
This drops and recreates all tables each time, so it's safe to re-run.
Expected counts: transactions 5,078,345 (5,177 laundering), accounts 518,581, laundering_attempts 370,
attempt_transactions 3,209, ofac_sdn 19,633, ofac_alt 20,231, ofac_add 25,285.

## 5. Folder layout

```
LaunderingLens\
  .env          database login (not in git)
  data\raw\     original files, never edited (not in git)
  docs\         architecture.md, prerequisites.md, eval-log.md (later)
```
