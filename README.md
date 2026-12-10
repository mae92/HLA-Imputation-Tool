# HLA Imputation Tool

<img width="1672" height="941" alt="Overview Diagram v2" src="https://github.com/user-attachments/assets/6450dcf1-93e0-4d98-8b72-8d0f453dd80e" />

**HLA Imputation Tool v1.1** is a locally deployable Windows application for haplotype-frequency-based imputation of extended HLA genotypes. It supports batch CSV processing and single-sample entry, phased diplotype ranking, independent unphased genotype ranking, and Excel quality-control reporting.

> **Research use only.** Imputed HLA assignments are estimates based on reference haplotypes and their frequencies. They are not equivalent to directly observed high-resolution typing and must not replace NGS or another validated typing method. The manuscript's validation metrics apply only to the specific workflow described below, not to every available configuration or to the new unphased ranking.

## Availability

- **Source code:** https://github.com/mae92/HLA-Imputation-Tool
- **Executable and distribution materials:** https://zenodo.org/records/21414456

## Install and run

1. Obtain the software package and extract it to a writable folder on Windows.
2. Keep the executable and its **Reference** folder together. Do not move only the executable to a different directory.
3. Launch the HLA Imputation Tool executable. If `Reference\hapref.sqlite` is absent or outdated, allow the application to rebuild it from the bundled reference CSV. Keep the reference CSV and conversion tables available.
4. Select **Batch Upload (.csv)** to load a CSV or **Single Sample Entry** to enter one record.
5. Choose the input type, resolution, loci, and matching settings. Select **Run Imputation**.
6. Review the results and **QC Summary**, then select **Export Excel** to save the workbook.

### Build from source

The application uses Windows Presentation Foundation (WPF), targeting **.NET 8.0 for Windows**. The repository identifies **ClosedXML 0.105.0** and **Microsoft.Data.Sqlite 8.0.5** as dependencies.

```bash
git clone https://github.com/mae92/HLA-Imputation-Tool.git
cd HLA-Imputation-Tool
dotnet restore
dotnet build --configuration Release
```

Build and run on Windows with the .NET 8 SDK and required desktop runtime. Keep reference resources in the locations expected by the application. The source checkout and distributed executable should correspond to the same release.

## Input

For batch processing, use a **comma-separated CSV** with one record per row and a header row. The expected fields are:

```text
TxID,Ethnicity,PatType,a1,a2,b1,b2,c1,c2,drb1,drb2,drb31,drb32,drb41,drb42,drb51,drb52,dqa1,dqa2,dqb1,dqb2,dpa1,dpa2,dpb1,dpb2
```

- `TxID`: sample identifier.
- `Ethnicity`: optional reference-population category; the current loader uses this header rather than `Race`.
- `PatType`: descriptive sample metadata.
- Paired locus columns: supplied HLA values; leave unknown values blank. DRB3, DRB4, and DRB5 are combined into the DRB345 output locus.
- For molecular mode, use supported HLA allele notation, such as `A*24:02`. For serological mode, choose **Serological** in the application and provide supported antigen values.
- Avoid commas inside individual CSV fields.

**Single Sample Entry** provides fields for the sample ID, optional ethnicity and patient type, and HLA typing. It also supports separate DRB3, DRB4, and DRB5 entries.

## Recommended manuscript-evaluated configuration

The published/manuscript evaluation used the following **molecular one-field strict-matching workflow**:

| Setting | Evaluated configuration |
|---|---|
| Input type | Molecular |
| Resolution | One-field |
| Principal selected loci | HLA-A, -B, -C, -DRB1, -DQB1 |
| Matching | Must Match Input (strict) |
| Iterative search | Off |
| Evaluation records | 11,551 |
| Comparison | Two-field NGS typing |

Under **Must Match Input**, an eligible diplotype must reproduce the selected input loci at one-field resolution; otherwise, that sample may fail. The imputation can return assignments at additional loci, including DRB3/4/5, DQA1, DPA1, and DPB1.

### Reference frequencies and ranking

The application searches reference haplotypes represented in two-field G-group form and uses population-specific frequency columns (`AFA`, `API`, `CAU`, `HIS`, `NAM`). When an input category is available, its panel is attempted first, followed as needed by a five-panel average and a highest-frequency fallback. These labels choose frequency panels; they do **not** infer genetic ancestry.

Eligible **phased diplotypes** are ranked by the product of the two haplotype frequency weights:

`DiplotypeFrequency = Haplotype1Frequency × Haplotype2Frequency`

The **unphased** calculation is distinct: it groups eligible phased diplotypes by their identical **complete nine-locus unordered genotype** (A, B, C, DRB1, DRB345, DQA1, DQB1, DPA1, DPB1), sums the diplotype weights within each group, and ranks those groups independently. Consequently, the highest-ranked phased diplotype and highest-ranked unphased genotype need not represent the same genotype.

`PercentOfTop15` is the candidate's percentage of the total weight among the **top 15 results of that ranking type**, not a calibrated probability of correctness.

## Other available settings

The current release also provides:

- **Raw, one-field, and two-field molecular handling**, with optional supported G-group conversion.
- **Serological input conversion** for A, B, C, DRB1, and DQB1, including ambiguous-input expansion (up to 50 candidate variants per base record).
- **Allow Mismatch**, which prioritizes the lowest observed one-field mismatch count and then frequency weight.
- **Iterative search**, which progressively relaxes enabled loci from the end of the configured search order while protecting the first three positions.
- **Configurable locus selection and search order**.
- **Batch and single-sample entry**.

These options are available in the application, but the manuscript's strict one-field concordance figures must **not** be attributed to these other configurations or to independently ranked unphased results without separate evaluation.

## Excel export: version 1.1

The current export contains **eight worksheets**:

| Worksheet | Contents |
|---|---|
| **Run Settings** | Configuration, ranking definitions, and run metadata. |
| **QC Report** | Success and concordance summaries with phased and unphased columns. |
| **Raw Input** | Loaded input values and metadata. |
| **Transformed Input** | Normalized/resolution-transformed input displayed at export time. |
| **Mismatch Review - Phased** | Selected phased result per sample, allele fields, frequency weights, mismatch and success details, and `CleaningSummary`. |
| **Mismatch Review - Unphased** | Highest-ranked unphased genotype represented by a compatible phased pairing, with aggregate genotype frequency and diagnostics. |
| **Top 15 - Phased** | Up to 15 phased diplotypes per sample, haplotypes, frequencies, ranks, and relative top-15 percentages. |
| **Top 15 Unphased** | Up to 15 complete unphased genotypes per sample, aggregate weights, compatible phased counts, representative haplotypes, and percentages. |

Review `FailureReason`, `Success`, `Mismatch`, `EthnicityStrategyUsed`, and `CleaningSummary` in the mismatch-review worksheets. Red allele highlighting flags differences from available cleaned input values; inferred values at untyped loci can also be highlighted. QC concordance measures agreement with supplied typing under the report's comparison rules, not independent clinical validity.

For complete output-column definitions, input instructions, and interpretation guidance, see the **HLA Imputation Tool v1.1 Usage Guide** included with the release.

## Manuscript evaluation summary

The following figures are from the manuscript-evaluated **strict molecular one-field workflow**; they are **not** v1.1 unphased validation results.

| Locus or group | Two-field concordance |
|---|---:|
| HLA-A | 94.4% |
| HLA-B | 92.7% |
| HLA-C | 96.0% |
| HLA-DRB1 | 84.2% |
| HLA-DRB3/4/5 | 92.3% |
| HLA-DQB1 | 91.7% |
| HLA-DQA1 | 95.8% |
| Overall non-DP concordance | 92.4% |

The A/B/C/DRB1/DQB1 configuration completed **11,547 of 11,551** attempted records.

### DP performance in the evaluated data

| Input condition | DPA1 | DPB1 |
|---|---:|---:|
| No DP input | 77.7% | 47.6% |
| One-field DPB1 included | 93.7% | 88.9% |

Adding one-field DPB1 changes the task to refinement within a known DPB1 first-field family. Do not rely on imputed DPA1 or DPB1 when direct DP typing is required.

### Validation limitations

- Internal single-center evaluation using simulated one-field inputs derived from NGS typing.
- No independent external validation or head-to-head same-cohort comparator analysis.
- Population category was unavailable for approximately half the records, and some strata were small.
- Performance varied by locus; DP results require particular caution.
- Clinical outcomes, antibody classification, and downstream molecular-mismatch agreement were not validated.
- Serological input, permissive matching, iterative fallback, and the v1.1 unphased ranking are not covered by the quoted concordance figures.

## Quality-control checklist

Before using or reporting results:

1. Record input type, resolution, selected loci, search order, and matching mode.
2. Confirm whether iterative search and G-group conversion were enabled.
3. Inspect Raw Input and Transformed Input.
4. Review failed records, mismatch highlighting, and `CleaningSummary`.
5. Review phased and unphased results separately; do not treat top-15 percentages as posterior probabilities.
6. Review QC evaluability and serological coverage before interpreting concordance percentages.
7. Retain the complete exported workbook and state whether the analysis used the manuscript-evaluated configuration or another available mode.

## Citation

**Software:** Use the exact citation supplied by the applicable Zenodo release: https://zenodo.org/records/21414456

**Manuscript:**

> Ellison MA, Xu Q, Zeevi A. *HLA Imputation Tool: a locally deployable application for batch imputation of extended HLA genotypes from one-field molecular typing.* Manuscript under review.

**NMDP reference:**

> Gragert L, Madbouly A, Bashyal P, Wadsworth K, Kempenich J, Bolon Y-T, Maiers M. Classical HLA allele and haplotype frequency estimates in US populations. *Human Immunology.* 2026;87:111792.

## Authors

- Mitchell Ellison — co-first and corresponding author
- Qingyong Xu — co-first author
- Adriana Zeevi

University of Pittsburgh Medical Center Histocompatibility Laboratory, Pittsburgh, Pennsylvania, USA.

## Contributing

Contributions should preserve reproducibility, per-record auditability, strict-mode behavior, distributed-template compatibility, and separation of parsing, normalization, search, ranking, QC, and export. Do not submit protected health information in public issues.

## Disclaimer

HLA Imputation Tool is research software. Users are responsible for validating performance for their intended workflow and reviewing QC information. Imputed assignments must not be represented as directly observed typing or used as the sole basis for clinical decisions.
