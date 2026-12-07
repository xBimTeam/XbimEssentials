# Model benchmarks

A Windows-only, opt-in BenchmarkDotNet harness comparing ESENT, SQLite and MemoryModel. It targets .NET 10 and does not change `IfcStore`'s global provider or set timing assertions.

From the repository root, build and prepare a dataset from a representative STEP `.ifc` file or `.ifczip` archive. The dataset directory must not already contain `model.xbim`, `model.xbimp`, or `manifest.json`; those files are never overwritten.

```powershell
dotnet build Xbim.Benchmarks\Xbim.Benchmarks.csproj -c Release
dotnet run --no-build -c Release --project Xbim.Benchmarks -- prepare C:\models\large.ifc C:\benchmark-data\large
# Or, using a separate dataset directory:
dotnet run --no-build -c Release --project Xbim.Benchmarks -- prepare C:\models\large.ifczip C:\benchmark-data\large-zip
```

An IFCZIP archive must have a STEP `.ifc` or `.stp` file as its first model entry; XML and `.step21` entries are not supported as the first model because the providers handle them differently. Each provider reads the archive directly, without a separate extraction step. The manifest hashes the original archive, and import measurements include decompression. Keep the source archive unchanged and at the same path for verification and runs.

Preparation imports the source into each database, persists them, records hashes of the source and databases, and checks schemas, entity counts and query/traversal checksums against MemoryModel. This is intentionally outside measured runs. Newly prepared SQLite files include a persistent reverse-reference index; existing files without the index still use the legacy scan, so prepare a fresh dataset when comparing the indexed implementation. The index increases import work and database size. Preparation can require substantial disk space: SQLite persistence uses a temporary backup alongside the destination, in addition to the temporary imported database. Cross-provider verification also loads the model into memory. Keep the source at the same path; never commit benchmark data or model files.

If preparation failed after both database files were created but before `manifest.json` was written, resume without importing the databases again:

```powershell
dotnet run --no-build -c Release --project Xbim.Benchmarks -- resume C:\models\large.ifczip C:\benchmark-data\large-zip
```

Use the same unchanged source and the two databases from that preparation. Resume cannot independently establish their provenance without a manifest: it rebuilds the MemoryModel baseline and verifies both databases against it before writing a manifest. Checksums are not proof of complete model equality. Verification can take substantial time and memory, and opening ESENT can change its file. Resume refuses to overwrite an existing manifest.

For indexed files, default inverse traversal batches reference-type lookups for candidate entities. This uses a bounded temporary lookup rather than a model-wide cache; references beyond the bound use normal lookup. Existing indexed datasets can use this optimization without being rebuilt. SQLite inverse caching retains activated relationship entities and their references until the scope is cleared or disposed, trading memory for faster repeated traversal. Beginning a transaction clears and bypasses the inverse cache until the transaction ends.

Run the complete matrix, or select particular workloads using BenchmarkDotNet filters:

```powershell
dotnet run --no-build -c Release --project Xbim.Benchmarks -- verify C:\benchmark-data\large
dotnet run --no-build -c Release --project Xbim.Benchmarks -- run C:\benchmark-data\large --filter *OpenBenchmarks*
dotnet run --no-build -c Release --project Xbim.Benchmarks -- run C:\benchmark-data\large --filter *ImportBenchmarks*
dotnet run --no-build -c Release --project Xbim.Benchmarks -- run C:\benchmark-data\large --filter *QueryBenchmarks*
```

Use `--job short` for a quick check and consult BenchmarkDotNet's `--help` for further options. Reports and machine/runtime information are written to `BenchmarkDotNet.Artifacts` in the working directory unless `--artifacts` specifies another location. Before every run, the harness checks the IFC and SQLite hashes and repeats a cached cross-provider correctness preflight; SQLite verification uses type, entity and inverse caches, independent of the measured scenarios. Every measured query also verifies its checksum. ESENT changes its file when opened, so its recorded hash is informational and its contents are checked by the preflight instead. A mismatch fails rather than reporting incomparable timings. The checksum is a practical order-independent guard, not a proof of complete model equality.

## What is measured

- **OpenDatabase:** provider `Open` of the prepared read-only database; disposal happens outside timing. MemoryModel has no persistent database and is intentionally excluded. This does not include `IfcStore.Open` schema detection and setup.
- **ImportIfc:** provider `Open` of the IFC into a temporary ESENT or SQLite database, or into MemoryModel. Model disposal and count verification are outside timing. It includes IFC reading and parsing but not copying the resulting model into a permanent database.
- **Products:** enumerate `IIfcProduct` labels. **Walls:** query the concrete `IfcWall` schema type. **ActivatedProducts:** enumerate with activation and access names.
- **InversesFirst:** open a fresh model outside timing, then include cache setup and product/property-set inverse traversal. **InversesWarm:** configure caches and perform one traversal outside timing, then time a repeated traversal. Queries also include cache setup, so optional caching costs are visible. Greedy activation configuration is outside timing.

## Cache and activation behavior

SQLite **type caching** eagerly reads stored entity labels and EXPRESS type IDs into a model-wide dictionary. It avoids repeated database type queries but does not cache entity objects or their property data. Setup costs time and memory even when only a small portion of the model is accessed. It is a snapshot: dispose it before editing and recreate it afterwards rather than relying on it to track committed changes.

SQLite **entity caching** retains entity objects as they are retrieved, keyed by label; it does not eagerly load the whole model. Later lookups can reuse the same object and, if already activated, its parsed properties and references. Retained memory grows with the entities accessed and may include their referenced objects. The model keeps weak references to cache scopes, so callers must retain and dispose them.

SQLite **inverse caching** lazily builds an in-memory lookup for each relationship type and property queried. It retains activated relationship entities and their references until cleared or disposed; it is separate from the optional entity and type caches. It cannot be started during a transaction, and starting a transaction clears it and bypasses it until that transaction ends. For a read-only traversal, keep the scopes alive for the operation and dispose them before editing; do not assume cached and uncached measurements use equivalent memory. ESENT entity caching is not an equivalent comparison: its implementation is a no-op.

Product-depth scenarios configure `AddActivationDepth<IIfcProduct>(2)`. Flex-depth scenarios configure depth 2 for `IIfcRelDefinesByProperties`, `IIfcRelDefinesByType`, `IIfcRelAssociatesClassification` and `IIfcRelAggregates`, without product depth. Configuration happens outside the measured operation. The indexed inverse-candidate path currently activates relationships directly, without applying configured relationship depths. Thus `SqliteFlex` alone does not demonstrate deeper activation for indexed `IsDefinedBy` lookups; with `SqliteFlexAllCaches`, inverse-cache-building type enumeration applies the configured depth and entity caching preserves shared instances. The inverse workload exercises `IsDefinedBy` and property definitions, not the other three Flex relationship inverses.

## Scenarios

Each row represents all five query workloads. Inverse (`I`), type (`T`) and entity (`E`) indicate explicit cache scopes; `P` means product depth 2, and `F` means the four Flex relationship depths above. A dash means no explicit cache or depth setting. The default SQLite scenario still uses the persistent reverse index when valid.

| Scenario | Backend | Settings |
|---|---|---|
| `EsentDefault` / `EsentInverse` | ESENT | - / I |
| `MemoryDefault` / `MemoryInverse` | MemoryModel | - / I |
| `SqliteDefault` | SQLite | - |
| `SqliteInverse` / `SqliteType` / `SqliteEntity` | SQLite | I / T / E |
| `SqliteInverseType` / `SqliteInverseEntity` / `SqliteTypeEntity` | SQLite | I+T / I+E / T+E |
| `SqliteAllCaches` | SQLite | I+T+E |
| `SqliteGreedy` | SQLite | P |
| `SqliteGreedyInverse` / `SqliteGreedyType` / `SqliteGreedyEntity` | SQLite | P+I / P+T / P+E |
| `SqliteGreedyInverseType` / `SqliteGreedyInverseEntity` / `SqliteGreedyTypeEntity` | SQLite | P+I+T / P+I+E / P+T+E |
| `SqliteCombined` | SQLite | P+I+T+E |
| `SqliteFlex` / `SqliteFlexAllCaches` | SQLite | F / F+I+T+E |

An iteration opens a fresh model; BenchmarkDotNet runs one invocation per iteration when iteration setup/cleanup is used. Cache scopes stay alive until iteration cleanup. Warm inverse iteration setup performs a full untimed traversal for every iteration.

## Focused runs for larger models

The full query matrix is 22 scenarios x 5 methods = 110 benchmarks, before open/import cases. For routine regression comparisons, start with ESENT default and inverse, SQLite default and inverse+type, and MemoryModel inverse. Run first and warm inverses using exact scenario endings so `SqliteInverseType` does not inadvertently include other combinations:

```powershell
dotnet run --no-build -c Release --project Xbim.Benchmarks -- run C:\benchmark-data\large --filter '*Inverses*(Scenario: EsentDefault)' '*Inverses*(Scenario: EsentInverse)' '*Inverses*(Scenario: SqliteDefault)' '*Inverses*(Scenario: SqliteInverseType)' '*Inverses*(Scenario: MemoryInverse)'
```

This selects 10 benchmarks. For faster first-traversal iteration, replace `*Inverses*` with `*InversesFirst` in each filter, selecting five; add warm cases when repeated traversal matters. Remove MemoryModel if its repeated untimed IFC imports make the run impractical, but retain it for occasional baselines. Use `--job short` for exploratory runs, then omit it for the full job. Filters do not skip the full cross-provider verification preflight.

Run `SqliteInverse`, `SqliteType`, `SqliteEntity`, other cache combinations and `SqliteAllCaches` only to investigate a regression or memory/performance trade-off. Keep the greedy and Flex cases for targeted activation experiments rather than routine runs; they have not shown a benefit for this inverse workload. For general comparisons, run open/import separately and filter `Products` and `ActivatedProducts` for default scenarios; include `Walls` only for a model that actually has walls. Keep all diagnostic cases available instead of deleting historical comparisons.

### Office2 reference results

On the indexed Office2 IFC2X3 MEP model (1,033,909 entities), a .NET 8 BenchmarkDotNet short run on an AMD Ryzen 5 5600X measured ESENT default inverses at 9.64 s first / 8.56 s warm, SQLite default at 13.87 s / 13.86 s, and SQLite inverse+type at 0.648 s / 0.090 s. SQLite inverse-only was 1.45 s / 0.891 s. These are three-iteration warm-OS-cache measurements from one machine and workload, not guarantees; the earlier all-caches short run gave approximately 0.6 s first / 0.05 s warm. No retained-memory comparison is included in these benchmark results.

Warm inverse iteration setup performs a full untimed traversal for every iteration. Uncached SQLite scenarios can therefore take a long time even when setup is not included in the reported measurement; select cases with `--filter` or use `--job dry` when exploring.

These are **warm OS-cache** measurements, not controlled cold-disk tests. The memory baseline imports the IFC rather than opening a database. Imports may have different parser and temporary-file behavior, and the correctness checks do not prove all IFC data is identical. Record model characteristics, disk, CPU, OS, runtime, commit and background load when sharing results. Benchmark large models on a sufficiently provisioned machine; the uncached inverse scan can be very slow. Use `--filter` to limit exploration. There are deliberately no performance thresholds.
