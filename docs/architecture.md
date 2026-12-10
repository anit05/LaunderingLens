# LaunderingLens: Architecture (initial draft, 10 Dec 2026)

> Draft. Nothing is built yet. This will change as we go, one step at a time.

## Goal

A multi-agent system that investigates anti-money-laundering (AML) alerts.
Plain code raises the alerts. AI agents investigate each one and recommend
escalate or close. A human investigator makes the decision.

## Overall flow

```
                 ┌──────────────────────────────┐
  data\raw  ───► │ Loader (one-time)            │ ──► Postgres
  (IBM + OFAC)   │ CSV → tables                 │     transactions, accounts,
                 └──────────────────────────────┘     patterns, ofac_*
                                                          │
                 ┌──────────────────────────────┐         │ reads
                 │ Alert service (plain code)   │ ◄───────┤
                 │ rules: big amount, many      │         │
                 │ transfers, etc.              │         │
                 └──────────────┬───────────────┘         │
                                │ AlertRaised (RabbitMQ)  │
                                ▼                         │
                 ┌──────────────────────────────┐         │
                 │ Investigation service        │         │
                 │                              │         │
                 │   Coordinator agent          │         │
                 │    ├─► Transaction-pattern   │ ── read-only tools
                 │    ├─► Money-trail agent     │         │
                 │    └─► Sanctions agent       │         │
                 │   writes summary + escalate/ │         │
                 │   close recommendation       │         │
                 └──────────────┬───────────────┘
                                │ CaseReady (RabbitMQ)
                                ▼
                 ┌──────────────────────────────┐
                 │ Case service + UI            │ ◄── Human investigator decides
                 └──────────────────────────────┘
```

## Components

| Component | What it does | Uses AI? |
|---|---|---|
| Loader | One-time load of the CSV files into Postgres | No |
| Alert service | Code rules flag suspicious accounts and publish `AlertRaised` | No |
| Coordinator agent | Decides which specialists to call, can send one back to dig deeper, writes the case summary and the escalate/close recommendation | Yes |
| Transaction-pattern agent | One account's activity: structuring (many small amounts), spikes, money in then straight out | Yes |
| Money-trail agent | Follows money across accounts: cycle, fan-out, fan-in, chains | Yes |
| Sanctions agent | Checks names against the OFAC list using code-based fuzzy matching | Yes (reads results from the code matcher) |
| Case service + UI | Shows the case and the evidence. The human decides. | No |

Agent tools are **read-only**. Agents can never change data.

## Why multi-agent here

The three specialist checks are independent of each other and can run in parallel.
That is where multi-agent setups help. They hurt on step-by-step sequential tasks.
The coordinator combines the results.

## Data sources (in `data\raw`)

| Source | Files | Used for |
|---|---|---|
| IBM AML synthetic data, HI-Small (CDLA-Sharing-1.0) | `HI-Small_Trans.csv` (~5M transfers, `Is Laundering` flag), `HI-Small_Patterns.txt` (370 laundering cases with type), `HI-Small_accounts.csv` (account → owner) | Transactions, plus answer keys for evaluation |
| OFAC SDN list (US Treasury) | `sdn.csv`, `alt.csv`, `add.csv` (no header row; `-0-` = empty; linked by ID) | Sanctions screening |

## Infrastructure

- Docker in WSL: Postgres and RabbitMQ (Keycloak later)
- AI switch: Ollama (local, used for testing first) or Azure OpenAI
- Monitoring: .NET Aspire / OpenTelemetry

## Evaluation (planned)

- A fixed test set of about 100 alerts
- Decision vs the IBM `Is Laundering` flag: catch rate and false-alarm rate
- Pattern found vs the IBM patterns file
- Every cited piece of evidence must exist in the database
- Checks on the order agents call tools in; cost and time per case
- Report quality: an AI judge plus spot checks by hand
- Compare three setups: rules only vs a single agent vs multi-agent
- Gate: a change must not lower the catch rate or the evidence check

## Failure log

Every evaluation failure gets an entry in `docs\eval-log.md`: the case, what went wrong,
the cause (prompt / tool / data / model / code rule), the fix, the result before and after,
and a note that it was kept as a regression case. One change at a time.

## Open decisions

- Postgres: a separate container (recommended) or reuse InvoiceAI's
- Loader: a .NET console tool with bulk COPY (recommended) or psql scripts
- Currency: keep amounts as they are, or convert to USD
