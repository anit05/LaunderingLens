# LaunderingLens: Data model (draft for review)

The Postgres tables the loader fills from `data\raw`. These are facts, checked against the actual files on 10 Dec 2026.

## Relationships

```
accounts (bank_id + account_number) ◄──── from / to ──── transactions (id)
                                                              ▲
                                                              │
laundering_attempts (id) ◄──── attempt_transactions ──────────┘

ofac_sdn (ent_num) ◄──── ofac_alt
                   ◄──── ofac_add
```

The OFAC tables are not linked to the IBM tables. The IBM owner names are made up.

## IBM tables

### transactions (~5.08M rows)
| Column | Type | From file column | Note |
|---|---|---|---|
| id | bigint PK | (none) | Generated. The file has no ID, and 9 rows are exact duplicates. |
| ts | timestamp | Timestamp | `2022/09/01 00:20`. The range is 1–18 Sep 2022. |
| from_bank | int | From Bank | `010` → 10 (needed to match accounts.bank_id) |
| from_account | text | Account (1st) | e.g. `8000EBD30` |
| to_bank | int | To Bank | |
| to_account | text | Account (2nd) | |
| amount_received | numeric(24,6) | Amount Received | 6 decimal places for Bitcoin |
| receiving_currency | text | Receiving Currency | 15 currencies, including Bitcoin |
| amount_paid | numeric(24,6) | Amount Paid | |
| payment_currency | text | Payment Currency | Differs from the receiving currency in 72,170 rows |
| payment_format | text | Payment Format | Cheque, Credit Card, ACH, Cash, Reinvestment, Wire, Bitcoin |
| is_laundering | boolean | Is Laundering | 5,177 rows are true (0.10%) |

Indexes: `(from_bank, from_account, ts)`, `(to_bank, to_account, ts)`, `(ts)`. These speed up looking up an account's money out, money in, and activity in a time window.

### accounts (518,581 rows)
| Column | Type | From file column | Note |
|---|---|---|---|
| bank_id | int | Bank ID | Part of the PK |
| account_number | text | Account Number | Part of the PK. Not unique on its own (8 repeats across banks). |
| bank_name | text | Bank Name | e.g. `Portugal Bank #4507` |
| entity_id | text | Entity ID | The owner. 166,207 owners; one owner can have many accounts. |
| entity_name | text | Entity Name | Made up, e.g. `Corporation #33520` |

Index: `(entity_id)`, to find all accounts of one owner.
Every transaction's sender and receiver exist in this table (checked).

### laundering_attempts (370 rows)
| Column | Type | Note |
|---|---|---|
| id | int PK | Order in the patterns file, starting at 1 |
| pattern_type | text | FAN-OUT 48, CYCLE 54, GATHER-SCATTER 51, STACK 43, RANDOM 41, BIPARTITE 49, FAN-IN 40, SCATTER-GATHER 44 |
| detail | text | e.g. `Max 16-degree Fan-Out` (empty for some types) |

### attempt_transactions (3,209 rows)
| Column | Type | Note |
|---|---|---|
| attempt_id | int FK → laundering_attempts | |
| transaction_id | bigint FK → transactions | |
| PK | (attempt_id, transaction_id) | |

Matched by the full line, since the pattern lines have exactly the same format as the transaction rows.
All 3,209 lines match exactly one transaction (checked; none are ambiguous).

## OFAC tables (files have no header row; `-0-` → NULL)

### ofac_sdn (~19.6K rows)
| Column | Type | Note |
|---|---|---|
| ent_num | int PK | |
| name | text | |
| sdn_type | text | individual / vessel / aircraft; NULL = entity (company) |
| program | text | e.g. `CUBA`, `SDGT` |
| title | text | |
| call_sign, vess_type, tonnage, grt, vess_flag, vess_owner | text | Ships and aircraft only |
| remarks | text | Often contains date of birth, nationality, etc. |

### ofac_alt (~20.2K rows)
| Column | Type | Note |
|---|---|---|
| ent_num | int FK → ofac_sdn | |
| alt_num | int PK | |
| alt_type | text | `aka`, `fka`, `nka` |
| alt_name | text | |
| remarks | text | |

### ofac_add (~25.3K rows)
| Column | Type | Note |
|---|---|---|
| ent_num | int FK → ofac_sdn | |
| add_num | int PK | |
| address | text | |
| city_state_postal | text | |
| country | text | |
| remarks | text | |

## Points to review

1. **Bank stored as a number** (`010` → 10). This is required: the accounts file writes banks without leading zeros.
2. **Generated transaction ID**, because there's no natural key (9 exact duplicate rows). The duplicates are kept as they are.
3. **Amounts kept in their original currency.** No USD conversion for now.
4. **Not every laundering row has a pattern:** 3,209 of the 5,177 belong to a pattern, and 1,968 are flagged laundering with no pattern type. This matters for evaluation: we can check "pattern found" only for the 3,209.
5. **Sanctions link:** the IBM owner names never match OFAC. To test the sanctions agent we'll need to plant some OFAC names on a few test accounts. That will be a separate, documented step later, not part of the load.
6. Time is stored without a time zone. The file gives none.
