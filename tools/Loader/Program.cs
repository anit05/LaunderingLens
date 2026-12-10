// One-time loader: data\raw (IBM + OFAC files) -> Postgres tables described in docs\data-model.md.
// Re-runnable: drops and recreates all tables each run.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;

var root = FindRoot();
var raw = Path.Combine(root, "data", "raw");
var env = ReadEnv(Path.Combine(root, ".env"));

var connString = new NpgsqlConnectionStringBuilder
{
    Host = "localhost",
    Port = int.Parse(env.GetValueOrDefault("POSTGRES_PORT", "5433")),
    Username = env["POSTGRES_USER"],
    Password = env["POSTGRES_PASSWORD"],
    Database = env["POSTGRES_DB"],
    CommandTimeout = 0,
}.ConnectionString;

await using var conn = new NpgsqlConnection(connString);
await conn.OpenAsync();

await Step("Create tables", () => Exec(conn, Sql.CreateTables));
await Step("Load accounts", () => LoadAccounts(conn, Path.Combine(raw, "ibm", "HI-Small_accounts.csv")));
await Step("Load transactions", () => LoadTransactions(conn, Path.Combine(raw, "ibm", "HI-Small_Trans.csv")));
await Step("Add keys and indexes", () => Exec(conn, Sql.KeysAndIndexes));
await Step("Load laundering patterns", () => LoadPatterns(conn, Path.Combine(raw, "ibm", "HI-Small_Patterns.txt")));
await Step("Load OFAC", () => LoadOfac(conn, Path.Combine(raw, "ofac")));
await Step("Add OFAC keys", () => Exec(conn, Sql.OfacKeys));
await Step("Analyze", () => Exec(conn, "ANALYZE;"));

Console.WriteLine();
Console.WriteLine("Row counts:");
foreach (var t in new[] { "transactions", "accounts", "laundering_attempts", "attempt_transactions", "ofac_sdn", "ofac_alt", "ofac_add" })
    Console.WriteLine($"  {t,-22} {await Scalar<long>(conn, $"SELECT count(*) FROM {t}"),12:N0}");
Console.WriteLine($"  {"laundering rows",-22} {await Scalar<long>(conn, "SELECT count(*) FROM transactions WHERE is_laundering"),12:N0}");
return;

// ---------------- loaders ----------------

static async Task LoadAccounts(NpgsqlConnection conn, string path)
{
    // File: Bank Name, Bank ID, Account Number, Entity ID, Entity Name
    await using var w = await conn.BeginBinaryImportAsync(
        "COPY accounts (bank_id, account_number, bank_name, entity_id, entity_name) FROM STDIN (FORMAT BINARY)");
    foreach (var r in ReadCsv(path).Skip(1))
    {
        await w.StartRowAsync();
        await w.WriteAsync(int.Parse(r[1], CultureInfo.InvariantCulture), NpgsqlDbType.Integer);
        await w.WriteAsync(r[2], NpgsqlDbType.Text);
        await w.WriteAsync(r[0], NpgsqlDbType.Text);
        await w.WriteAsync(r[3], NpgsqlDbType.Text);
        await w.WriteAsync(r[4], NpgsqlDbType.Text);
    }
    await w.CompleteAsync();
}

static async Task LoadTransactions(NpgsqlConnection conn, string path)
{
    await using var w = await conn.BeginBinaryImportAsync($"COPY transactions ({Sql.TransactionColumns}) FROM STDIN (FORMAT BINARY)");
    using var reader = new StreamReader(path, Encoding.UTF8);
    await reader.ReadLineAsync(); // header
    long n = 0;
    while (await reader.ReadLineAsync() is { } line)
    {
        if (line.Length == 0) continue;
        await WriteTransaction(w, line.Split(','));
        if (++n % 1_000_000 == 0) Console.WriteLine($"    {n:N0} rows");
    }
    await w.CompleteAsync();
}

static async Task LoadPatterns(NpgsqlConnection conn, string path)
{
    // Pattern lines have the same 11 columns as the transactions file.
    // Stage them, then link each to its transaction by matching every column.
    await Exec(conn, $"CREATE TEMP TABLE pattern_lines (attempt_id int, {Sql.TransactionColumnDefs});");

    var attempts = new List<(int Id, string Type, string? Detail)>();
    await using (var w = await conn.BeginBinaryImportAsync($"COPY pattern_lines (attempt_id, {Sql.TransactionColumns}) FROM STDIN (FORMAT BINARY)"))
    {
        const string begin = "BEGIN LAUNDERING ATTEMPT - ";
        int current = 0;
        foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("END ")) continue;
            if (line.StartsWith(begin))
            {
                var rest = line[begin.Length..];
                var colon = rest.IndexOf(':');
                var type = (colon < 0 ? rest : rest[..colon]).Trim();
                var detail = colon < 0 ? null : rest[(colon + 1)..].Trim();
                attempts.Add((++current, type, string.IsNullOrEmpty(detail) ? null : detail));
                continue;
            }
            await w.StartRowAsync();
            await w.WriteAsync(current, NpgsqlDbType.Integer);
            await WriteTransactionFields(w, line.Split(','));
        }
        await w.CompleteAsync();
    }

    await using (var w = await conn.BeginBinaryImportAsync("COPY laundering_attempts (id, pattern_type, detail) FROM STDIN (FORMAT BINARY)"))
    {
        foreach (var a in attempts)
        {
            await w.StartRowAsync();
            await w.WriteAsync(a.Id, NpgsqlDbType.Integer);
            await w.WriteAsync(a.Type, NpgsqlDbType.Text);
            await WriteText(w, a.Detail);
        }
        await w.CompleteAsync();
    }

    await Exec(conn, Sql.LinkPatterns);

    var lines = await Scalar<long>(conn, "SELECT count(*) FROM pattern_lines");
    var linked = await Scalar<long>(conn, "SELECT count(*) FROM attempt_transactions");
    var multi = await Scalar<long>(conn,
        "SELECT count(*) FROM (SELECT attempt_id, transaction_id FROM attempt_transactions GROUP BY 1,2 HAVING count(*) > 1) x");
    Console.WriteLine($"    {attempts.Count} attempts, {lines:N0} pattern lines, {linked:N0} linked to a transaction");
    if (lines != linked || multi > 0)
        throw new InvalidOperationException($"Pattern linking mismatch: {lines} lines vs {linked} links ({multi} duplicates).");
}

static async Task LoadOfac(NpgsqlConnection conn, string dir)
{
    // No header row. "-0-" means empty. Column order from OFAC's file documentation.
    await CopyOfac(conn, Path.Combine(dir, "sdn.csv"),
        "ofac_sdn (ent_num, name, sdn_type, program, title, call_sign, vess_type, tonnage, grt, vess_flag, vess_owner, remarks)", 12);
    await CopyOfac(conn, Path.Combine(dir, "alt.csv"), "ofac_alt (ent_num, alt_num, alt_type, alt_name, remarks)", 5);
    await CopyOfac(conn, Path.Combine(dir, "add.csv"), "ofac_add (ent_num, add_num, address, city_state_postal, country, remarks)", 6);
}

static async Task CopyOfac(NpgsqlConnection conn, string path, string target, int columns)
{
    // The first column (and the second for alt/add) are integer IDs; the rest are text.
    var intColumns = target.StartsWith("ofac_sdn") ? 1 : 2;
    await using var w = await conn.BeginBinaryImportAsync($"COPY {target} FROM STDIN (FORMAT BINARY)");
    foreach (var r in ReadCsv(path))
    {
        if (r.Count == 1 && string.IsNullOrWhiteSpace(r[0])) continue;
        if (r.Count != columns) throw new InvalidDataException($"{Path.GetFileName(path)}: expected {columns} columns, got {r.Count}");
        await w.StartRowAsync();
        for (int i = 0; i < columns; i++)
        {
            var v = OfacValue(r[i]);
            if (i < intColumns) await w.WriteAsync(int.Parse(v!, CultureInfo.InvariantCulture), NpgsqlDbType.Integer);
            else await WriteText(w, v);
        }
    }
    await w.CompleteAsync();
}

// ---------------- row writers ----------------

static async Task WriteTransaction(NpgsqlBinaryImporter w, string[] f)
{
    await w.StartRowAsync();
    await WriteTransactionFields(w, f);
}

static async Task WriteTransactionFields(NpgsqlBinaryImporter w, string[] f)
{
    // Timestamp, From Bank, Account, To Bank, Account, Amount Received, Receiving Currency,
    // Amount Paid, Payment Currency, Payment Format, Is Laundering
    if (f.Length != 11) throw new InvalidDataException($"Expected 11 columns, got {f.Length}: {string.Join(',', f)}");
    var inv = CultureInfo.InvariantCulture;
    await w.WriteAsync(DateTime.ParseExact(f[0], "yyyy/MM/dd HH:mm", inv), NpgsqlDbType.Timestamp);
    await w.WriteAsync(int.Parse(f[1], inv), NpgsqlDbType.Integer);
    await w.WriteAsync(f[2], NpgsqlDbType.Text);
    await w.WriteAsync(int.Parse(f[3], inv), NpgsqlDbType.Integer);
    await w.WriteAsync(f[4], NpgsqlDbType.Text);
    await w.WriteAsync(decimal.Parse(f[5], inv), NpgsqlDbType.Numeric);
    await w.WriteAsync(f[6], NpgsqlDbType.Text);
    await w.WriteAsync(decimal.Parse(f[7], inv), NpgsqlDbType.Numeric);
    await w.WriteAsync(f[8], NpgsqlDbType.Text);
    await w.WriteAsync(f[9], NpgsqlDbType.Text);
    await w.WriteAsync(f[10] == "1", NpgsqlDbType.Boolean);
}

static async Task WriteText(NpgsqlBinaryImporter w, string? v)
{
    if (v is null) await w.WriteNullAsync();
    else await w.WriteAsync(v, NpgsqlDbType.Text);
}

static string? OfacValue(string v)
{
    v = v.Trim();
    return v.Length == 0 || v == "-0-" ? null : v;
}

// ---------------- helpers ----------------

// Minimal CSV reader: handles quoted fields, doubled quotes, commas/newlines inside quotes,
// and the trailing end-of-file character (0x1A) that OFAC files have.
static IEnumerable<List<string>> ReadCsv(string path)
{
    var text = File.ReadAllText(path, Encoding.UTF8).TrimEnd('\x1A', '\r', '\n');
    var row = new List<string>();
    var sb = new StringBuilder();
    bool inQuotes = false;
    for (int i = 0; i < text.Length; i++)
    {
        char c = text[i];
        if (inQuotes)
        {
            if (c != '"') sb.Append(c);
            else if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; }
            else inQuotes = false;
        }
        else if (c == '"') inQuotes = true;
        else if (c == ',') { row.Add(sb.ToString()); sb.Clear(); }
        else if (c == '\n') { row.Add(sb.ToString()); sb.Clear(); yield return row; row = new List<string>(); }
        else if (c != '\r') sb.Append(c);
    }
    row.Add(sb.ToString());
    yield return row;
}

static string FindRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, ".env"))) dir = dir.Parent;
    return dir?.FullName ?? throw new FileNotFoundException("Could not find LaunderingLens root (.env). Run from inside the project folder.");
}

static Dictionary<string, string> ReadEnv(string path) =>
    File.ReadAllLines(path)
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.StartsWith('#') && l.Contains('='))
        .ToDictionary(l => l[..l.IndexOf('=')].Trim(), l => l[(l.IndexOf('=') + 1)..].Trim());

static async Task Exec(NpgsqlConnection conn, string sql)
{
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<T> Scalar<T>(NpgsqlConnection conn, string sql)
{
    await using var cmd = new NpgsqlCommand(sql, conn);
    return (T)(await cmd.ExecuteScalarAsync())!;
}

static async Task Step(string name, Func<Task> action)
{
    Console.WriteLine($"{name}...");
    var sw = Stopwatch.StartNew();
    await action();
    Console.WriteLine($"  done in {sw.Elapsed.TotalSeconds:N1}s");
}

static class Sql
{
    public const string TransactionColumns =
        "ts, from_bank, from_account, to_bank, to_account, amount_received, receiving_currency, amount_paid, payment_currency, payment_format, is_laundering";

    public const string TransactionColumnDefs = """
        ts timestamp NOT NULL,
        from_bank int NOT NULL,
        from_account text NOT NULL,
        to_bank int NOT NULL,
        to_account text NOT NULL,
        amount_received numeric(24,6) NOT NULL,
        receiving_currency text NOT NULL,
        amount_paid numeric(24,6) NOT NULL,
        payment_currency text NOT NULL,
        payment_format text NOT NULL,
        is_laundering boolean NOT NULL
        """;

    public const string CreateTables = $"""
        DROP TABLE IF EXISTS attempt_transactions, laundering_attempts, transactions, accounts,
                             ofac_alt, ofac_add, ofac_sdn CASCADE;

        CREATE TABLE accounts (
            bank_id int NOT NULL,
            account_number text NOT NULL,
            bank_name text NOT NULL,
            entity_id text NOT NULL,
            entity_name text NOT NULL
        );

        CREATE TABLE transactions (
            id bigint GENERATED ALWAYS AS IDENTITY,
            {TransactionColumnDefs}
        );

        CREATE TABLE laundering_attempts (
            id int PRIMARY KEY,
            pattern_type text NOT NULL,
            detail text
        );

        CREATE TABLE attempt_transactions (
            attempt_id int NOT NULL,
            transaction_id bigint NOT NULL
        );

        CREATE TABLE ofac_sdn (
            ent_num int NOT NULL, name text, sdn_type text, program text, title text,
            call_sign text, vess_type text, tonnage text, grt text, vess_flag text, vess_owner text, remarks text
        );
        CREATE TABLE ofac_alt (ent_num int NOT NULL, alt_num int NOT NULL, alt_type text, alt_name text, remarks text);
        CREATE TABLE ofac_add (ent_num int NOT NULL, add_num int NOT NULL, address text, city_state_postal text, country text, remarks text);
        """;

    // Added after the bulk load (much faster than maintaining them during COPY).
    public const string KeysAndIndexes = """
        ALTER TABLE accounts ADD PRIMARY KEY (bank_id, account_number);
        CREATE INDEX ix_accounts_entity ON accounts (entity_id);

        ALTER TABLE transactions ADD PRIMARY KEY (id);
        CREATE INDEX ix_tx_from ON transactions (from_bank, from_account, ts);
        CREATE INDEX ix_tx_to   ON transactions (to_bank, to_account, ts);
        CREATE INDEX ix_tx_ts   ON transactions (ts);

        ALTER TABLE transactions ADD CONSTRAINT fk_tx_from FOREIGN KEY (from_bank, from_account) REFERENCES accounts (bank_id, account_number);
        ALTER TABLE transactions ADD CONSTRAINT fk_tx_to   FOREIGN KEY (to_bank, to_account)     REFERENCES accounts (bank_id, account_number);
        """;

    public const string LinkPatterns = """
        INSERT INTO attempt_transactions (attempt_id, transaction_id)
        SELECT p.attempt_id, t.id
        FROM pattern_lines p
        JOIN transactions t
          ON  t.from_bank = p.from_bank AND t.from_account = p.from_account
          AND t.ts = p.ts
          AND t.to_bank = p.to_bank AND t.to_account = p.to_account
          AND t.amount_received = p.amount_received AND t.receiving_currency = p.receiving_currency
          AND t.amount_paid = p.amount_paid AND t.payment_currency = p.payment_currency
          AND t.payment_format = p.payment_format AND t.is_laundering = p.is_laundering;

        ALTER TABLE attempt_transactions ADD PRIMARY KEY (attempt_id, transaction_id);
        ALTER TABLE attempt_transactions ADD FOREIGN KEY (attempt_id) REFERENCES laundering_attempts (id);
        ALTER TABLE attempt_transactions ADD FOREIGN KEY (transaction_id) REFERENCES transactions (id);
        CREATE INDEX ix_attempt_tx_tx ON attempt_transactions (transaction_id);
        """;

    public const string OfacKeys = """
        ALTER TABLE ofac_sdn ADD PRIMARY KEY (ent_num);
        ALTER TABLE ofac_alt ADD PRIMARY KEY (alt_num);
        ALTER TABLE ofac_add ADD PRIMARY KEY (add_num);
        ALTER TABLE ofac_alt ADD FOREIGN KEY (ent_num) REFERENCES ofac_sdn (ent_num);
        ALTER TABLE ofac_add ADD FOREIGN KEY (ent_num) REFERENCES ofac_sdn (ent_num);
        CREATE INDEX ix_ofac_alt_ent ON ofac_alt (ent_num);
        CREATE INDEX ix_ofac_add_ent ON ofac_add (ent_num);
        """;
}
