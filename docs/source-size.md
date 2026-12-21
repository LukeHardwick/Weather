# Source size through Phase 4.5

Physical lines including comments and blank lines, counted per file. The Git baseline is `450d254`. The pre-Phase 1 column is from the local source backup made after UInt16 work and before Phase 1. That snapshot already excluded the read harnesses. The Phase 4 count includes untracked source files. Excludes build output, dependencies, project files, configuration, data, archived experiments and prose.

| Source | Git baseline | Before Phase 1 | Phase 4 | Change since Phase 1 began |
|---|---:|---:|---:|---:|
| Weather.Core | 574 | 767 | 907 | +140 |
| Weather.Data excluding migrations | 794 | 923 | 1,140 | +217 |
| Weather.Ingest | 965 | 840 | 1,340 | +500 |
| **Production C# excluding migrations** | **2,333** | **2,530** | **3,387** | **+857** |
| Tests | 602 | 830 | 1,104 | +274 |
| Benchmarks excluding migrations | 1,091 | 1,531 | 471 | −1,060 |
| Read harness tools | 869 | 0 | 0 | 0 |
| **C# excluding migrations** | **4,895** | **4,891** | **4,962** | **+71** |
| EF migrations, designers and snapshots across projects | 3,851 | 4,480 | 2,076 | −2,404 |
| **All C#** | **8,746** | **9,371** | **7,038** | **−2,333** |
| Shell scripts | 58 | 58 | 38 | −20 |
| Python recovery test | 0 | 0 | 155 | +155 |
| Standalone SQL including the hourly audit | 268 | 296 | 28 | −268 |
| **Total** | **9,072** | **9,725** | **7,259** | **−2,466** |

The migration category includes custom PostgreSQL SQL embedded in migrations. It is excluded from the production subtotal to isolate runtime application code. The largest reductions came from replacing the migration history and retiring comparison benchmarks. The runtime increase includes the NetCDF input contract, persisted publication metadata, recovery and reporting.

## Phase 4.5

The same count on the working tree after the maintainability pass includes named states and delegates, extracted orchestration and verification methods, and explicit exit-code precedence.

| Source | Phase 4 | Phase 4.5 | Change |
|---|---:|---:|---:|
| Weather.Core | 907 | 926 | +19 |
| Weather.Data excluding migrations | 1,140 | 1,161 | +21 |
| Weather.Ingest | 1,340 | 1,408 | +68 |
| **Production C# excluding migrations** | **3,387** | **3,495** | **+108** |
| Tests | 1,104 | 1,149 | +45 |
| Python recovery test | 155 | 179 | +24 |
| Other counted sources | 2,613 | 2,613 | 0 |
| **Total** | **7,259** | **7,436** | **+177** |
