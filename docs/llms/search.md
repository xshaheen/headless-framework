---
domain: Search
packages: Search, Search.PostgreSql, Search.PostgreSql.EntityFramework
---

# Search

> Language-agnostic trigram search, custom script-folding rule sets, and a built-in Arabic (+ Latin) search key preset. A closed, versioned `SearchRuleSet` compiles into both a single-pass C# normalizer and an `IMMUTABLE STRICT PARALLEL SAFE` PostgreSQL function, so in-memory highlighting and database queries never disagree. `ArabicSearchRuleSet.V1` ships out of the box (folding hamza seats, alef, teh marbuta, alef maksura, Persian/Urdu/Kurdish variants, tashkeel, tatweel, Quranic marks, presentation forms, and accented Latin letters), and `SearchRuleSetBuilder` lets any app define its own script or domain normalizer.

## Orientation

`Headless.Search.PostgreSql` ships the database function and needs no EF Core. `Headless.Search.PostgreSql.EntityFramework` adds the EF Core model helpers on top of it. The default path:

```csharp
// Ship the Arabic database function: resources provision creates ar_norm_v1 before any EF Core migration runs.
builder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString).AddArabicSearch());

// Or ship a custom SearchRuleSet function (e.g. Latin accent-folding) without Arabic:
// builder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString)
//     .AddSearchFunction("LatinSearch", "1", "latin_norm_v1", latinRules));

// In the DbContext: one rule version per model, then a stored key per searchable column.
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.HasHeadlessArabicSearch(ArabicSearchVersion.V1);
    modelBuilder.Entity<Person>(entity => entity.HasArabicSearchKey(p => p.Name, p => p.NameSearch));
}

// Query: the database normalizes the term with the function that built the stored keys.
// A term with no searchable character ("!!!", only tashkeel, null) matches no rows.
var people = await db.People
    .WhereArabicSearchMatches(p => p.NameSearch, term)
    .ToListAsync(ct);

// One term over several keys: a row matches when any key does, with the same empty-term guard.
var byTitleOrKeyword = await db.Articles
    .WhereArabicSearchMatchesAny([a => a.TitleSearch, a => a.KeywordSearch], term)
    .ToListAsync(ct);

// Typo-tolerant matching and relevance ranking (pair with PostgreSqlSearch.WithWordSimilarityThreshold):
var ranked = await db.People
    .WhereArabicSearchMatches(p => p.NameSearch, term, SearchMatchMode.WordSimilarity)
    .OrderByArabicSearchRank(p => p.NameSearch, term)
    .ThenBy(p => p.Id)
    .ToListAsync(ct);

// Language-agnostic trigram search on any text column (no HasHeadlessArabicSearch or AddArabicSearch required):
// entity.HasTrigramIndex(a => a.Title);
var articles = await db.Articles
    .WhereTrigramMatches(a => a.Title, term, SearchMatchMode.WordSimilarity)
    .OrderByTrigramRank(a => a.Title, term)
    .ThenBy(a => a.Id)
    .ToListAsync(ct);

// Custom normalized search key with any EF Core-mapped DbFunction:
// entity.HasNormalizedSearchKey(a => a.Title, a => a.TitleSearch, "latin_norm_v1", functionSchema: "headless");
var normalized = await db.Articles
    .WhereNormalizedSearchMatches(a => a.TitleSearch, term, t => MySearchFunctions.LatinNorm(t), SearchMatchMode.WordSimilarity)
    .OrderByNormalizedSearchRank(a => a.TitleSearch, term, t => MySearchFunctions.LatinNorm(t))
    .ThenBy(a => a.Id)
    .ToListAsync(ct);
```

`HasArabicSearchKey` maps `NameSearch` to `GENERATED ALWAYS AS ("headless".ar_norm_v1("Name")) STORED` with a GIN `gin_trgm_ops` index. `HasHeadlessArabicSearch` declares the `pg_trgm` extension. The next scaffolded migration creates all three. `Name` keeps the original text for display. The application never writes `NameSearch`.

## Agent Rules

- Match in the database, never in C#. Query with `WhereArabicSearchMatches(p => p.Key, term)`, which normalizes the term with the database function that built the stored keys. Use `ArabicSearchNormalizer` only for highlighting and in-memory filtering, because a term built in C# can silently disagree with the stored keys.
- Highlight with `ArabicSearchNormalizer.FindMatches(text, term, version)` (or `SearchRuleSet.FindMatches` for a custom rule set), never with `IndexOf` on a normalized key. Deleted marks, expansions, and collapsed separators shift key offsets, so a key offset does not point at the match in the original text.
- Use `WhereArabicSearchMatches`, not a hand-written `EF.Functions.Like(key, "%" + ArabicSearchFunctions.Key(term) + "%")`. The hand-written form matches every row for a term whose key is empty (`"!!!"`, only tashkeel, `null`), because EF Core turns it into `LIKE '%%'`. The helper adds the guard.
- To match a term against several keys, call `WhereArabicSearchMatchesAny([a => a.TitleSearch, a => a.KeywordSearch], term)` (or `WhereNormalizedSearchMatchesAny`, `WhereTrigramMatchesAny`), not one subquery per key and not a hand-written `||`.
- Before you treat two equal or contained keys as the same text (deduplication, import matching, linking records), call `ArabicSearchNormalizer.HasLetterWithoutKey(text, version)` on both texts. When it returns `true`, the key stands for only part of the text: `"咖啡 250g"` has the key `"250g"`, which `"espresso 250g"` contains. Compare such texts another way, or send them to review. `false` means only that no letter was lost: symbols and digits of other scripts still leave no trace in a key (`"C++"` and `"C"` share `"c"`). For a search box, check the term when a partial match would mislead: `"قهوة 咖啡"` searches for `"قهوه"` alone.
- Never use `string.Contains` on a key. Npgsql translates it to `strpos`, which the trigram index cannot serve.
- Add no LIKE escaping. A normalized term holds only alphabet characters and single spaces, never `%`, `_`, or `\`.
- Require a minimum term length where the table is large. A term under three characters gives the trigram index nothing to look up, so the query scans. The helper enforces no minimum.
- Pass the same version everywhere. `HasHeadlessArabicSearch(version)` fixes it for the whole model, and `ArabicSearchNormalizer.Normalize` takes it with no default.
- Call `HasHeadlessArabicSearch` before you configure any entity that calls `HasArabicSearchKey`. Without it, `HasArabicSearchKey` throws `InvalidOperationException`.
- Configure `ToTable` and `HasColumnName` before calling `HasTrigramIndex`, `HasArabicSearchKey`, `HasNormalizedSearchKey`, or `HasLocalizedTextSearchKey`, or pass `sourceColumn` explicitly (including when a model-finalizing naming convention renames columns after `OnModelCreating`). Each helper reads the table and source column names when called, so a later rename is missed. Chain index customizations such as `.HasDatabaseName(...)` or `.HasFilter(...)` off `HasTrigramIndex(...)` rather than `HasIndex(...)`.
- Pass `HasHeadlessArabicSearch(version, schema)` the same schema as `PostgreSqlSearchOptions.Schema`. Both default to `headless`.
- Never `CREATE OR REPLACE` a search function, and never edit a released rule. A stored key keeps the value its function computed at write time, so a replaced function makes stored keys disagree with new query terms, with no error. A rule change ships as a new version and a new function.

## Core Concepts

### The rule table

`ArabicSearchRuleSet.V1` is the whole contract: an output alphabet, one-to-one mappings, expansions, and deletions. A key is built in four steps:

1. Each expansion character becomes its string: the lam-alef ligatures `ﻻ ﻷ ﻹ ﻵ` (and their final forms) become `لا`, `ﷲ` becomes `الله`, and `æ œ ĳ þ ß` become `ae oe ij th ss`.
2. Each mapped character becomes its target, and each deleted character is removed without a space.
3. Every run of characters outside the alphabet becomes one space. Whitespace, punctuation, hyphens, apostrophes, symbols, emoji, and every other script are separators, so `"عبد-الله"` and `"عبد الله"` share a key. `HasLetterWithoutKey` says when a letter was lost this way.
4. Leading and trailing spaces are trimmed. `null` stays `null`.

| Group | V1 rules |
| --- | --- |
| Alphabet | `0-9`, `a-z`, and the 29 base Arabic letters `ء ا ب ت ث ج ح خ د ذ ر ز س ش ص ض ط ظ ع غ ف ق ك ل م ن ه و ي` |
| Alef | `آ أ إ ٱ ٲ ٳ ٵ` → `ا` |
| Waw | `ؤ ٶ ٷ` and `ۄ ۅ ۆ ۇ ۈ ۉ ۊ ۋ ۏ` → `و` |
| Yeh | `ى ئ ی ے ۓ ٸ` and `ؠ ؽ ؾ ؿ ۍ ێ ې ۑ` → `ي` |
| Heh | `ة ھ ہ ۀ ۂ ۃ ە ۿ` → `ه` |
| Kaf | `ک ڪ ګ ڬ ڭ ڮ ػ ؼ`, gaf `گ` and `ڰ ڱ ڲ ڳ ڴ` → `ك` |
| Other letters | `پ ٻ ڀ ٮ` → `ب`; `ٹ ٺ ٿ` → `ت`; `چ ڃ ڄ ڇ` → `ج`; `ڈ`–`ڐ ۮ` → `د`; `ڑ ڕ ۯ` → `ر`; `ژ` → `ز`; `ڤ ڥ ڦ` → `ف`; `ٯ ڨ` → `ق`; `ں ڻ` → `ن`; `ڵ ڶ ڷ ڸ` → `ل`; `ۻ` → `ض` |
| Kept distinct | `ذ` is not folded into `د`, because that fold merges different names (`منذر`, `مندر`) |
| Digits | Arabic-Indic `٠-٩` and Persian `۰-۹` → `0-9` |
| Latin | `A-Z` → `a-z`; Latin-1 Supplement and Latin Extended-A letters → their ASCII base (`é` → `e`, `ł` → `l`, `ñ` → `n`) |
| Deleted | Tatweel; tanwin, harakat, shadda, and sukun; combining madda and hamza (U+0653–U+0655) and other Arabic combining marks; superscript alef; Quranic annotation marks; small waw and small yeh; high hamza; combining Latin diacritics; soft hyphen, zero-width characters, and bidi controls |
| Presentation forms | Every positional form of the letters above (Arabic Presentation Forms-B, and the single-letter forms of Forms-A) folds like its base letter. Multi-letter ligatures other than lam-alef and `ﷲ` are separators |

Teh marbuta and alef maksura fold in the key only. The source column keeps the original spelling.

PostgreSQL and .NET compute the same key whatever Unicode version each ships, and the database locale and collation do not change it. Decomposed input folds like composed input: `ا` + U+0654 gives the same key as `أ`, because the combining hamza and madda are deleted.

### Versions

A rule version is frozen once released. `ArabicSearchVersion.V1` maps to the SQL function `ar_norm_v1`. A rule change adds a new version and a new function (`ar_norm_v2`). The old function stays, because another table may still use it. To move a model to a new version:

1. Change `HasHeadlessArabicSearch` to the new version and scaffold a migration.
2. Replace the scaffolded drop-and-add of each key column with `migrationBuilder.SetArabicSearchKeyExpression(table, column, sourceColumn, version, schema)`, which runs `ALTER TABLE … ALTER COLUMN … SET EXPRESSION AS (…)`.

`SET EXPRESSION` needs PostgreSQL 17 or later. It rewrites every row and rebuilds the table's indexes under an `ACCESS EXCLUSIVE` lock, so plan it like any table rewrite. On PostgreSQL 16 or earlier, drop the key column and add it again with its index. During a rolling deploy, replicas still on the old version query old-version terms against new-version keys and can miss matches until the deploy completes. Nothing errors, because both functions exist.

## Choosing a Provider

PostgreSQL is the only provider. The function needs PostgreSQL 14 or later. The version upgrade path needs PostgreSQL 17.

---

## Headless.Search

The rule table, the C# normalizer, and the provider-agnostic `AddHeadlessSearch` entry point.

### Setup

```bash
dotnet add package Headless.Search
```

The normalizer needs no registration:

```csharp
var key = ArabicSearchNormalizer.Normalize("أَحْمَد  عبد-الله", ArabicSearchVersion.V1); // "احمد عبد الله"
```

To highlight matches, find their ranges in the original text:

```csharp
var text = "دليل الأَحْذِيَة الرياضية";

foreach (var match in ArabicSearchNormalizer.FindMatches(text, "احذيه", ArabicSearchVersion.V1))
{
    var matched = text.Substring(match.Start, match.Length); // "أَحْذِيَة"
}
```

`AddHeadlessSearch(setup => …)` requires exactly one `Use…` provider call. It throws `InvalidOperationException` when there is none or more than one, or when it is called twice.

**Verify:** in a unit test, assert that `ArabicSearchNormalizer.Normalize("فاطمه", ArabicSearchVersion.V1)` equals `ArabicSearchNormalizer.Normalize("فاطمة", ArabicSearchVersion.V1)`.

### Design and runtime behavior

- `SearchRuleSetBuilder` rejects `U+0000`, UTF-16 surrogates (`U+D800`–`U+DFFF`), control characters, spaces, and SQL `LIKE` metacharacters (`%`, `_`, `\`) in the output alphabet so compiled C# and PostgreSQL normalizers always agree and unescaped `LIKE` queries stay safe.
- `ArabicSearchNormalizer.Normalize(value, version)` returns `null` for `null`, `""` for text with no alphabet character, and otherwise words separated by single spaces. Normalizing a key again returns it unchanged. It allocates one string per call.
- `FindMatches(text, term)` on `SearchRuleSet`, and `ArabicSearchNormalizer.FindMatches(text, term, version)`, return `SearchMatchRange(Start, Length)` values in UTF-16 code units of the original text, left to right. They find a match exactly when the text's key contains the term's key, as `WhereArabicSearchMatches` does in `Substring` mode; a match that only `WordSimilarity` finds has no range. A `null` text, a `null` term, or a term with an empty key (`"!!!"`, only tashkeel) returns an empty list.
- A range covers the deleted characters and separators inside the match and the deleted characters right after its last letter, so a slice keeps the letter's tashkeel. A mark the rule set does not delete is a separator, so one after the last letter stays outside the range. A match that starts or ends inside an expansion covers the whole source character (`ﻻ`, `æ`). Ranges never overlap: an occurrence that shares a source character with the previous match is not reported.
- `HasLetterWithoutKey(text)` on `SearchRuleSet`, and `ArabicSearchNormalizer.HasLetterWithoutKey(text, version)`, return `true` when the text holds a letter (Unicode category Lu, Ll, Lt, Lm, or Lo, outside the basic plane too) that the rules neither keep, map, expand, nor delete. Punctuation, symbols, emoji, white space, digits of other scripts, deleted characters (tatweel, tashkeel), and unpaired surrogates do not count; `null` and `""` return `false`. Unit and ligature letters do count: V1 has no rule for `µ`, `ª`, `º`, or `ﷺ`. The check stops at the first such letter and allocates nothing, so it can run over every row of a large file. It reads the .NET runtime's Unicode tables, unlike the key, so do not store its answer.
- `ArabicSearchRuleSet.For(version)` returns a version's rows (`OutputAlphabet`, `Mappings`, `Expansions`, `Deletions`), so another provider can render its own function from the same table. An undefined version throws `ArgumentOutOfRangeException`.

---

## Headless.Search.PostgreSql

Creates the `ar_norm_v1` function as a schema-runner step. It references no EF Core package, so SQL and Dapper code can call the function directly. EF Core models add [Headless.Search.PostgreSql.EntityFramework](#headlesssearchpostgresqlentityframework).

### Setup

```bash
dotnet add package Headless.Search.PostgreSql
```

```csharp
// Provider options only (for pg_trgm readiness health checks or trigram-only search):
builder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString));
// Provision the built-in Arabic (+ Latin) search function (ar_norm_v1):
builder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString).AddArabicSearch());
// Provision localized_text_v1(jsonb) to index LocalizedText JSONB columns across all languages:
builder.Services.AddHeadlessSearch(setup => setup.UsePostgreSql(connectionString).AddArabicSearch().AddLocalizedTextSearch());
// Provision a custom SearchRuleSet function:
builder.Services.AddHeadlessSearch(setup => setup
    .UsePostgreSql(connectionString)
    .AddSearchFunction("LatinSearch", "1", "latin_norm_v1", latinRules));
// Or reuse the connection from services.AddPostgreSqlSql(connectionString): setup.UsePostgreSql().AddArabicSearch();
// Or bind options: setup.UsePostgreSql(builder.Configuration.GetSection("Search")).AddArabicSearch();
// Or: setup.UsePostgreSql(options => { options.ConnectionString = cs; options.Schema = "search"; }).AddArabicSearch();
```

[Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features) describes the parameterless overload and the shared `headless` schema.

Deploy the function with `dotnet MyApp.dll resources provision` (or `deploy`). A host start never creates it.

**Verify:** `dotnet MyApp.dll resources verify -n PostgreSql/headless/ArabicSearch` reports `Ok`. Before provisioning, the host start fails, naming the missing resource and `resources provision`.

### Configuration

Canonical section `Headless:Search:PostgreSql` (`PostgreSqlSearchOptions.SectionPath`). Parameterless `UsePostgreSql()` binds this section when `IConfiguration` is registered and falls back to the shared connection from `AddPostgreSqlSql(...)` when `ConnectionString` is unset. Ships a generated `ConfigurationSchema.json` for IDE completion; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required unless `DataSource` is set | The database that receives the function. |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source. |
| `Schema` | `headless` | Validated as a PostgreSQL identifier. An EF Core model passes the same schema to `HasHeadlessArabicSearch`. |

### Design and runtime behavior

- The function is `IMMUTABLE STRICT PARALLEL SAFE`, so PostgreSQL accepts it in a generated column and an index. It ignores the database locale and collation.
- `resources provision` creates the function through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts) and records steps `ArabicSearch/1`–`2` (and `LocalizedTextSearch/1`–`2` when `AddLocalizedTextSearch()` is registered) in `headless_schema_history`. A host start only verifies the history and fails fast when a step is missing. Step `2` checks argument types (`text` / `jsonb`) so same-named overloads do not suppress creation; neither step replaces an existing function.
- `AddLocalizedTextSearch()` provisions `"schema".localized_text_v1(jsonb)`, an `IMMUTABLE STRICT PARALLEL SAFE` function that trims and concatenates every non-blank top-level JSON string value in deterministic key order (`COLLATE "C"`) separated by a single space. Verify it in readiness checks with `o.RequireLocalizedTextSearch(schema)`.
- `resources purge` and `resources delete` report this feature as `Unsupported`, because dropping the function would cascade into the application's key columns.
- Create the database with a UTF-8 aware locale: a libc `*.UTF-8` locale such as `en_US.UTF-8` (the official Docker image's default), an ICU locale, or the builtin `C.UTF-8`. `pg_trgm` takes word characters from `LC_CTYPE`. Under libc `LC_CTYPE = 'C'`, no non-ASCII letter is a word character: `show_trgm` returns nothing for non-ASCII scripts, `similarity` and `%` never match them, and `LIKE` stays correct but the trigram index cannot narrow it, so every query rechecks every row. Call `PostgreSqlSearch.EnsureReadyAsync(connectionString)` or register the opt-in readiness health check `builder.Services.AddHealthChecks().AddPostgreSqlSearch()` (default name `search-postgresql`) to verify UTF-8 `pg_trgm` support; pass a `configure` callback with `o.RequireFunction(name, sampleInput, expectedOutput, schema)` (or `o.RequireArabicSearch()` for `ar_norm_v1`) to also verify SQL normalization functions in the same round trip.
- For `SearchMatchMode.WordSimilarity`, wrap the connection string with `PostgreSqlSearch.WithWordSimilarityThreshold(connectionString)` (default `0.5`; PostgreSQL's built-in default `0.6` misses common single-character typos on short words). It injects `-c pg_trgm.word_similarity_threshold=0.5` into Npgsql startup `Options` so pooled connections keep the default across `DISCARD ALL`, while preserving any operator-supplied `pg_trgm.word_similarity_threshold` already in `Options`.
- Without EF Core, query with the function in SQL: `WHERE name_search LIKE '%' || headless.ar_norm_v1(@term) || '%'`, against a column declared `GENERATED ALWAYS AS (headless.ar_norm_v1(name)) STORED` with a GIN `gin_trgm_ops` index. Guard an empty term yourself, as `WhereArabicSearchMatches` does.
- The key columns, their indexes, and the `pg_trgm` extension belong to the application's own migrations. `CREATE EXTENSION pg_trgm` needs a role allowed to create it. Managed PostgreSQL services list `pg_trgm` among their trusted extensions.

---

## Headless.Search.PostgreSql.EntityFramework

EF Core model helpers for the PostgreSQL function: the stored key column and its index, the query function mapping, and the version migration helper.

### Setup

```bash
dotnet add package Headless.Search.PostgreSql.EntityFramework
```

1. Register the function with `AddHeadlessSearch(setup => setup.UsePostgreSql(...))`, as [Headless.Search.PostgreSql](#headlesssearchpostgresql) shows.
2. Configure the model as in [Orientation](#orientation).
3. Scaffold a migration and register it with `AddDbContextMigrations<TContext>()`.

**Verify:** the scaffolded migration adds `CREATE EXTENSION pg_trgm`, the computed key column, and its GIN index. After `resources provision`, a test that inserts `أحمد` finds the row with `WhereArabicSearchMatches(p => p.NameSearch, "احمد")`.

| Member | Effect |
| --- | --- |
| `modelBuilder.HasHeadlessArabicSearch(version, schema = "headless")` | Maps `ArabicSearchFunctions.Key` to `"schema".ar_norm_v{n}`, declares `pg_trgm`, and fixes the version and schema for the model's keys. |
| `entity.HasArabicSearchKey(p => p.Source, p => p.Key, sourceColumn = null)` | A stored generated key column computed from a `string?` or `LocalizedText?` source column, with a GIN `gin_trgm_ops` index. For `LocalizedText?`, the expression wraps the column in `ar_norm_v{n}(localized_text_v1("Source"))` (requires `AddLocalizedTextSearch()`). |
| `entity.HasArabicSearchKey(p => p.Source, "KeyProperty", sourceColumn = null)` | The same, as a shadow `string` property (supports both `string?` and `LocalizedText?` sources). Query it with `EF.Property<string>(entity, "KeyProperty")`. |
| `entity.HasLocalizedTextSearchKey(e => e.Source, e => e.Key, functionSchema = "headless", sourceColumn = null)` | A stored generated key column computed by `"schema".localized_text_v1("Source")` on a `LocalizedText?` column, with a GIN `gin_trgm_ops` index for language-agnostic `WhereTrigramMatches` / `OrderByTrigramRank`. Also supports a shadow `keyProperty` overload. |
| `entity.HasTrigramIndex(e => e.Column)` / `entity.HasTrigramIndex("Column")` | Declares `pg_trgm` on the model and adds a GIN `gin_trgm_ops` index on any text column, with no normalization function required. |
| `entity.HasNormalizedSearchKey(e => e.Source, e => e.Key, functionName, functionSchema = null, sourceColumn = null)` | A stored generated key column computed by any immutable PostgreSQL function, with a GIN `gin_trgm_ops` index. Supports both `string?` and `LocalizedText?` sources (wrapping `LocalizedText?` in `localized_text_v1`) and shadow `keyProperty` overloads. |
| `query.WhereTrigramMatches(e => e.Column, term, mode = SearchMatchMode.Substring)` | Language-agnostic case-insensitive `ILIKE` (escaping `%`, `_`, `\`) or `ILIKE` + `pg_trgm` `<%` on any text column. A blank or `null` term matches no rows. |
| `query.WhereTrigramMatchesAny([e => e.Column1, e => e.Column2], term, mode = SearchMatchMode.Substring)` | `WhereTrigramMatches` over several columns: keeps rows where any column matches. |
| `query.OrderByTrigramRank(e => e.Column, term)` / `ThenByTrigramRank(...)` | Orders descending by `COALESCE(word_similarity(@term, column), 0.0)`, putting exact matches ahead of typos and `NULL` columns last. |
| `query.WhereNormalizedSearchMatches(e => e.Key, term, normalizer, mode = SearchMatchMode.Substring)` | Keeps rows whose stored key matches `normalizer(term)` via `LIKE` (`Substring`) or `LIKE` + `pg_trgm` `<%` (`WordSimilarity`), guarding empty normalized keys. |
| `query.WhereNormalizedSearchMatchesAny([e => e.Key1, e => e.Key2], term, normalizer, mode = SearchMatchMode.Substring)` | `WhereNormalizedSearchMatches` over several keys built with the same function: keeps rows where any key matches. |
| `query.OrderByNormalizedSearchRank(e => e.Key, term, normalizer)` / `ThenByNormalizedSearchRank(...)` | Orders descending by `COALESCE(word_similarity(normalizer(@term), key), 0.0)`, coalescing nullable keys to `0.0`. |
| `migrationBuilder.SetNormalizedSearchKeyExpression(table, column, sourceColumn, functionName, schema = null, functionSchema = null)` | Rebuilds a stored normalized search key with another SQL function through `SET EXPRESSION`. |
| `query.WhereArabicSearchMatches(p => p.Key, term, mode = SearchMatchMode.Substring)` | Keeps rows matching the term's normalized key: `Substring` uses `LIKE`, `WordSimilarity` uses `LIKE` or `pg_trgm` `<%`. A term with an empty key, `null` included, matches no rows. |
| `query.WhereArabicSearchMatchesAny([p => p.Key1, p => p.Key2], term, mode = SearchMatchMode.Substring)` | `WhereArabicSearchMatches` over several keys: keeps rows where any key matches. A term with an empty key matches no rows. |
| `query.OrderByArabicSearchRank(p => p.Key, term)` / `ThenByArabicSearchRank(...)` | Orders descending by `COALESCE(word_similarity(ar_norm_v{n}(@term), key), 0.0)`, putting exact matches ahead of typos and nullable keys last. |
| `ArabicSearchFunctions.Key(term)` | Translates to the mapped function in a query. Throws `InvalidOperationException` when called outside one. |
| `migrationBuilder.SetArabicSearchKeyExpression(table, column, sourceColumn, version, schema = null, functionSchema = "headless")` | Rebuilds a key with another version's function through `SET EXPRESSION`. |

`WhereTrigramMatches`, `WhereTrigramMatchesAny`, `OrderByTrigramRank`, `ThenByTrigramRank`, `WhereNormalizedSearchMatches`, `WhereNormalizedSearchMatchesAny`, `OrderByNormalizedSearchRank`, and `ThenByNormalizedSearchRank` are in namespace `System.Linq`, holder `HeadlessPostgreSqlSearchQueryableExtensions`. `WhereArabicSearchMatches`, `WhereArabicSearchMatchesAny`, `OrderByArabicSearchRank`, and `ThenByArabicSearchRank` are in namespace `System.Linq`, holder `HeadlessArabicSearchQueryableExtensions`.

### Design and runtime behavior

- `AddSearchFunction`, `PostgreSqlSearchFunction.CreateSql`, and `PostgreSqlLocalizedTextSearchFunction.CreateSql` require valid PostgreSQL identifiers (`[A-Za-z_][A-Za-z0-9_]*`, at most 63 characters) for schema and function names, and guard function creation by exact argument types (`text` / `jsonb`) as well as name.
- `PostgreSqlSearchHealthCheck` observes live configuration reloads through `IOptionsMonitor<PostgreSqlSearchOptions>`.
- `PostgreSqlSearch.EnsureReadyAsync(DbConnection, ...)` checks catalog existence (`to_regprocedure` / `to_regnamespace`) before invoking functions on an already-open `NpgsqlConnection`, so missing objects do not abort an active caller transaction.
- `HasTrigramIndex` and `HasArabicSearchKey` write a named index (`IX_{Table}_{Property}_trgm`) with `HasMethod("gin")` and `HasOperators("gin_trgm_ops")` so it coexists cleanly with B-tree or unique indexes on the same property, and declare the `pg_trgm` extension. `HasArabicSearchKey` also writes `HasComputedColumnSql(..., stored: true)`.
- `resources provision` applies EF Core migrations (`AddDbContextMigrations<TContext>()`) after every schema step, whatever the registration order, so a migration that adds a key column finds the function. A script-based deploy applies the exported Headless schema script before the EF Core migration script or bundle.
- `WhereTrigramMatches` trims `term`, emits `WHERE FALSE` for blank/`null` terms, escapes `\`, `%`, and `_` in the `ILIKE` pattern, and uses `ILIKE` (`Substring`) or `ILIKE ... OR @trimmed <% column` (`WordSimilarity`).
- `WhereArabicSearchMatches` sends the term as a parameter and emits `key LIKE '%' || COALESCE(headless.ar_norm_v1(@term), '') || '%' ESCAPE '' AND length(headless.ar_norm_v1(@term))::int > 0` in `Substring` mode, or `(key LIKE ... OR headless.ar_norm_v1(@term) <% key) AND length(...) > 0` in `WordSimilarity` mode. The GIN `gin_trgm_ops` index serves both arms via a `Bitmap Index Scan`. The length condition excludes an empty or `null` key.
- `WhereArabicSearchMatchesAny` and `WhereNormalizedSearchMatchesAny` emit `(key1 LIKE … OR key2 LIKE …)` under one empty-key guard. `WhereTrigramMatchesAny` emits `column1 ILIKE … OR column2 ILIKE …`, or `WHERE FALSE` for a blank or `null` term. PostgreSQL can combine the trigram indexes with a `BitmapOr`; when one key has no trigram index, it scans the table. The whole term must match inside one key, so `"قهوة تركية"` does not match a row with `قهوة` in one key and `تركية` in the other. An empty key list throws `ArgumentException`.
- `OrderByTrigramRank` / `ThenByTrigramRank` and `OrderByArabicSearchRank` / `ThenByArabicSearchRank` coalesce `word_similarity` to `0.0` so rows with a `NULL` column or key never float above matches under PostgreSQL's default `DESC NULLS FIRST`.
