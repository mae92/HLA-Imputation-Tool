using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Text;
using HLAImputation.Models;

namespace HLAImputation.Services
{
    public sealed class ImputationEngine
    {
        private readonly ReferenceStore _store;

        // TEMPORARY DIAGNOSTICS: writes to %TEMP%\HLAImputationTiming.log
        private static readonly object TimingLogLock = new object();
        private static void TimingLog(string message)
        {
            lock (TimingLogLock)
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "HLAImputationTiming.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
        }

        // ===========================================================
        // UNPHASED GENOTYPE AGGREGATION
        // ===========================================================
        //
        // One accumulator represents one canonical unphased genotype.
        // Every accepted phased diplotype mapping to the genotype
        // contributes its frequency to FrequencySum.
        private sealed class UnphasedGenotypeAccumulator
        {
            public string Key { get; set; } = "";

            public double FrequencySum { get; set; }

            public int CompatiblePhasedDiplotypeCount { get; set; }

            public DiplotypeResult? RepresentativeDiplotype { get; set; }
        }

        // Settings driven by GUI
        public int MaxHaplotypes { get; set; } = 1000000;
        public bool MustMatchInput { get; set; } = true;

        // Input conversion mode: "Raw", "TwoField", "OneField"
        public string InputResolutionMode { get; set; } = "Raw";

        // Use locus flags
        public Dictionary<string, bool> UseLocus { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            { "A", true }, { "B", true }, { "C", true },
            { "DRB1", true }, { "DRB345", true },
            { "DQB1", true }, { "DQA1", true },
            { "DPB1", true }, { "DPA1", true }
        };

        // Search order controlled by GUI (default matches your pipeline doc) [1](https://upmchs-my.sharepoint.com/personal/ellisoniima_upmc_edu/_layouts/15/Doc.aspx?sourcedoc=%7B321304C1-EB93-4927-9379-E5184A9B5802%7D&file=Imputation%20Pipeline%20Description%2002062026.docx&action=default&mobileredirect=true&DefaultItemOpen=1)
        public List<string> SearchOrder { get; set; } = new List<string>
        {
            "A","B","DRB1","DQB1","C","DQA1","DRB345","DPB1","DPA1"
        };

        public string IfNoEthnicityListedUse { get; set; } = "FiveEthnicityAverage";
        public string IfNoHapsForEthnicityUse { get; set; } = "HighestOfAnyEthnicity";

        public ImputationEngine(ReferenceStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        // Ethnicity Handling Strategy:
        // Ethnicity provided: CAU → FiveEthnicityAverage → HighestOfAnyEthnicity ✅
        // No ethnicity: FiveEthnicityAverage → HighestOfAnyEthnicity ✅

        // Compatibility wrapper.
        //
        // Existing callers that only need the selected rank-1 diplotype
        // can continue calling ProcessSingle().
        public DiplotypeResult? ProcessSingle(
            InputRecord input,
            out string failureReason,
            out string ethnicityStrategyUsed)
        {
            return ProcessCandidateSet(
                input,
                out failureReason,
                out ethnicityStrategyUsed)
                .Best;
        }


        // Main imputation method.
        //
        // This returns:
        //   1. The selected rank-1 diplotype
        //   2. The Top 15 diplotypes from the winning ethnicity tier
        //   3. All reference-supported phase arrangements of the
        //      selected unphased genotype
        public ImputationCandidateSet ProcessCandidateSet(
            InputRecord input,
            out string failureReason,
            out string ethnicityStrategyUsed)
        {
            failureReason = "";
            ethnicityStrategyUsed = "";

            var transformed =
                TransformInputForImputation(input);

            bool hasEthnicity =
                !string.IsNullOrWhiteSpace(input.Ethnicity);

            var attempts =
                new List<(string Column, string Label)>();

            if (hasEthnicity)
            {
                string ethnicityColumn =
                    input.Ethnicity
                        .Trim()
                        .ToUpperInvariant();

                attempts.Add(
                    (
                        ethnicityColumn,
                        "Ethnicity-specific (" +
                        ethnicityColumn +
                        ")"
                    ));

                attempts.Add(
                    (
                        "FiveEthnicityAverage",
                        "Five-ethnicity average " +
                        "(fallback after ethnicity)"
                    ));

                attempts.Add(
                    (
                        "HighestOfAnyEthnicity",
                        "Highest of any ethnicity " +
                        "(fallback after five-ethnicity average)"
                    ));
            }
            else
            {
                attempts.Add(
                    (
                        "FiveEthnicityAverage",
                        "Five-ethnicity average " +
                        "(no ethnicity listed)"
                    ));

                attempts.Add(
                    (
                        "HighestOfAnyEthnicity",
                        "Highest of any ethnicity " +
                        "(fallback after five-ethnicity average)"
                    ));
            }

            string lastFailureReason =
                "Imputation failed.";

            foreach (var attempt in attempts)
            {
                ethnicityStrategyUsed =
                    attempt.Label;

                TimingLog($"START TxID={input.TxID} tier={attempt.Column} strict={MustMatchInput} maxHaps={MaxHaplotypes} loci={string.Join(",", UseLocus.Where(x => x.Value).Select(x => x.Key))}");
                var retrievalTimer = Stopwatch.StartNew();
                var candidates =
                    _store.QueryTopHaplotypesForColumn(
                        transformed,
                        orderedLoci: SearchOrder,
                        useLocus: UseLocus,
                        topN: MaxHaplotypes,
                        freqCol: attempt.Column);
                retrievalTimer.Stop();
                TimingLog($"RETRIEVAL tier={attempt.Column} seconds={retrievalTimer.Elapsed.TotalSeconds:F3} candidates={candidates?.Count ?? 0}");

                if (candidates == null ||
                    candidates.Count == 0)
                {
                    lastFailureReason =
                        "No candidate haplotypes were found using " +
                        attempt.Column +
                        ".";

                    continue;
                }

                var sortTimer = Stopwatch.StartNew();
                candidates =
                    candidates
                        .OrderByDescending(
                            h => h.Frequency)
                        .ToList();
                sortTimer.Stop();
                TimingLog($"SORT seconds={sortTimer.Elapsed.TotalSeconds:F3}");

                bool singleHaplotypeCandidate =
                    candidates.Count == 1;

                // This method now produces both:
                // 1. Top 15 phased diplotypes
                // 2. Top 15 unphased genotype groups
                var rankingTimer = Stopwatch.StartNew();
                var rankedSet =
                    FindRankedPhasedAndUnphasedResults(
                        transformed,
                        candidates,
                        phasedKeep: 15,
                        unphasedKeep: 15);
                rankingTimer.Stop();
                TimingLog($"RANKING TOTAL seconds={rankingTimer.Elapsed.TotalSeconds:F3} phasedTop={rankedSet.Top15.Count} unphasedTop={rankedSet.Top15Unphased.Count}");

                if (rankedSet.Top15.Count == 0)
                {
                    lastFailureReason =
                        MustMatchInput
                            ? "No diplotype fully matched the input " +
                              "at the one-field level using " +
                              attempt.Column +
                              " (Must Match Input / strict mode)."
                            : "No acceptable diplotype could be formed " +
                              "using " +
                              attempt.Column +
                              ".";

                    continue;
                }

                var best =
                    rankedSet.Top15[0];

                best.FinalSelection =
                    singleHaplotypeCandidate
                        ? "single haplotype homozygous imputation"
                        : "highest phased diplotype frequency";

                best.EthnicityStrategyUsed =
                    ethnicityStrategyUsed;

                best.FailureReason = "";

                best.IsSingleHaplotypeImputation =
                    singleHaplotypeCandidate;

                // Apply the winning ethnicity strategy to all retained
                // phased diplotypes.
                foreach (var diplotype in rankedSet.Top15)
                {
                    diplotype.EthnicityStrategyUsed =
                        ethnicityStrategyUsed;
                }

                // Apply rank and ethnicity information to the unphased rows.
                for (int index = 0;
                     index < rankedSet.Top15Unphased.Count;
                     index++)
                {
                    var genotype =
                        rankedSet.Top15Unphased[index];

                    genotype.Rank =
                        index + 1;

                    genotype.Ethnicity =
                        transformed.Ethnicity;

                    if (genotype.RepresentativeDiplotype != null)
                    {
                        genotype.RepresentativeDiplotype
                            .EthnicityStrategyUsed =
                            ethnicityStrategyUsed;

                        genotype.RepresentativeDiplotype
                            .FinalSelection =
                            "highest-frequency phase within " +
                            "ranked unphased genotype";
                    }
                }

                rankedSet.Best =
                    best;

                return rankedSet;
            }

            failureReason =
                lastFailureReason;

            return new ImputationCandidateSet();
        }


        private InputRecord TransformInputForImputation(InputRecord input)
        {
            // Create a deep-ish copy (so UI can still show raw values if desired)
            var copy = new InputRecord
            {
                TxID = input.TxID,
                Ethnicity = input.Ethnicity,
                PatType = input.PatType,
                Loci = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            };

            foreach (var kv in input.Loci)
            {
                var locus = kv.Key;
                var a1 = kv.Value[0];
                var a2 = kv.Value[1];

                // If locus excluded by user, blank it out for imputation (impute as missing)
                if (UseLocus.ContainsKey(locus) && !UseLocus[locus])
                {
                    copy.Loci[locus] = new[] { "", "" };
                    continue;
                }

                // Apply resolution mode
                if (InputResolutionMode == "OneField")
                {
                    a1 = AlleleUtils.ToOneField(a1);
                    a2 = AlleleUtils.ToOneField(a2);
                }
                else if (InputResolutionMode == "TwoField")
                {
                    a1 = AlleleUtils.ToTwoField(a1);
                    a2 = AlleleUtils.ToTwoField(a2);
                }
                // Raw = unchanged

                copy.Loci[locus] = new[] { a1, a2 };
            }

            return copy;
        }


        private ImputationCandidateSet FindRankedPhasedAndUnphasedResults(
            InputRecord input,
            List<Haplotype> candidates,
            int phasedKeep,
            int unphasedKeep)
        {
            var topPhased =
                new List<DiplotypeResult>(phasedKeep);

            // ===========================================================
            // COMPLETE NINE-LOCUS UNPHASED GENOTYPE DEFINITION
            // ===========================================================
            //
            // Selected loci continue to control:
            //   - Candidate haplotype identification
            //   - Input matching
            //   - Mismatch calculations
            //
            // All nine loci define the complete unphased genotype.
            //
            // This prevents different complete HLA genotypes from
            // being combined simply because they match at the
            // selected input loci.

            string[] requiredLoci =
            {
                "A",
                "B",
                "C",
                "DRB1",
                "DRB345",
                "DQA1",
                "DQB1",
                "DPA1",
                "DPB1"
            };

            // Preserve the configured search order while ensuring
            // each locus appears only once.

            var activeLoci = SearchOrder
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Verify that all nine required loci are present.

            if (activeLoci.Count != requiredLoci.Length ||
                requiredLoci.Any(locus =>
                    !activeLoci.Contains(
                        locus,
                        StringComparer.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    "Complete unphased genotype ranking requires " +
                    "all nine HLA loci in SearchOrder.");
            }

            var unphasedGroups =
                new Dictionary<string, UnphasedGenotypeAccumulator>(
                    StringComparer.OrdinalIgnoreCase);

            int bestMismatch =
                int.MaxValue;

            // Input allele count is constant across all diplotypes for this sample.
            int inputAlleleCount = CountInputAlleles(input);
            int candidateCount =
                candidates.Count;

            // Cache the nine full-resolution alleles for each candidate once.
            // The public BuildUnphasedKey method and its output format stay unchanged.
            var cachedAlleles = new string[candidateCount][];
            for (int k = 0; k < candidateCount; k++)
            {
                var row = new string[activeLoci.Count];
                for (int locusIndex = 0; locusIndex < activeLoci.Count; locusIndex++)
                    row[locusIndex] = candidates[k].Alleles.TryGetValue(activeLoci[locusIndex], out var allele)
                        ? allele ?? "" : "";
                cachedAlleles[k] = row;
            }
            string[] keyPrefixes = activeLoci.Select(locus => locus + "=").ToArray();
            var loopTimer = Stopwatch.StartNew();
            long evaluatedPairs = 0;
            long acceptedPairs = 0;
            long unphasedTicks = 0;
            TimingLog($"PAIR SEARCH START candidates={candidateCount} theoreticalPairs={(long)candidateCount * (candidateCount + 1) / 2:N0}");

            // Strict mode: build inverted one-field allele indexes once.
            // For each h1, a compatible h2 must supply every input allele
            // not already present in h1. Bitsets preserve all valid pairs.
            // Allow-mismatch mode retains its original exhaustive search.
            var strictRequirements = new List<(string Locus, string Allele)>();
            var strictMasks = new Dictionary<(string Locus, string Allele), System.Collections.BitArray>();
            if (MustMatchInput)
            {
                foreach (var locus in SearchOrder)
                {
                    if (!UseLocus.TryGetValue(locus, out bool enabled) || !enabled ||
                        !input.Loci.TryGetValue(locus, out var inputAlleles))
                        continue;

                    foreach (var allele in inputAlleles)
                    {
                        if (string.IsNullOrWhiteSpace(allele)) continue;
                        var requirement = (Locus: locus, Allele: OneField(allele));
                        if (!strictMasks.ContainsKey(requirement))
                        {
                            strictRequirements.Add(requirement);
                            strictMasks[requirement] = new System.Collections.BitArray(candidateCount);
                        }
                    }
                }

                for (int k = 0; k < candidateCount; k++)
                {
                    foreach (var requirement in strictRequirements)
                    {
                        if (candidates[k].Alleles.TryGetValue(requirement.Locus, out var value) &&
                            OneField(value) == requirement.Allele)
                            strictMasks[requirement][k] = true;
                    }
                }
            }

            for (int i = 0;
                 i < candidateCount;
                 i++)
            {
                if (i > 0 && i % 1000 == 0)
                    TimingLog($"PAIR PROGRESS i={i}/{candidateCount} seconds={loopTimer.Elapsed.TotalSeconds:F1} evaluated={evaluatedPairs:N0} accepted={acceptedPairs:N0} uniqueGenotypes={unphasedGroups.Count:N0} unphasedSeconds={unphasedTicks * 1.0 / Stopwatch.Frequency:F2}");
                Haplotype h1 =
                    candidates[i];

                System.Collections.BitArray? eligiblePartners = null;
                if (MustMatchInput)
                {
                    foreach (var requirement in strictRequirements)
                    {
                        if (h1.Alleles.TryGetValue(requirement.Locus, out var value) &&
                            OneField(value) == requirement.Allele)
                            continue;

                        if (eligiblePartners == null)
                            eligiblePartners = (System.Collections.BitArray)strictMasks[requirement].Clone();
                        else
                            eligiblePartners.And(strictMasks[requirement]);
                    }
                }

                for (int j = i;
                     j < candidateCount;
                     j++)
                {
                    // The original mismatch calculation remains the final authority.
                    if (eligiblePartners != null && !eligiblePartners[j])
                        continue;
                    evaluatedPairs++;
                    Haplotype h2 =
                        candidates[j];

                    int mismatchCutoff =
                        MustMatchInput
                            ? 0
                            : bestMismatch;

                    int mismatch =
                        CalculateMismatchOneField(
                            input,
                            h1,
                            h2,
                            mismatchCutoff);

                    // Strict mode accepts only zero-mismatch pairs.
                    if (MustMatchInput &&
                        mismatch != 0)
                    {
                        continue;
                    }

                    // In allow-mismatch mode, a lower mismatch tier
                    // replaces all results accumulated from a worse tier.
                    if (!MustMatchInput &&
                        mismatch < bestMismatch)
                    {
                        bestMismatch =
                            mismatch;

                        topPhased.Clear();
                        unphasedGroups.Clear();
                    }

                    // Ignore results outside the selected minimum-mismatch tier.
                    if (!MustMatchInput &&
                        mismatch != bestMismatch)
                    {
                        continue;
                    }

                    acceptedPairs++;
                    // The frequency formula is unchanged: H1 * H2.
                    double pairFrequency = h1.Frequency * h2.Frequency;

                    // Only the best phasedKeep entries need DiplotypeResult objects.
                    // Equal-frequency ties preserve the original encounter order.
                    bool qualifiesForPhasedTop = phasedKeep > 0 &&
                        (topPhased.Count < phasedKeep ||
                         pairFrequency > topPhased[topPhased.Count - 1].FreqDip);

                    // Every accepted pair still contributes to the complete
                    // nine-locus unphased genotype frequency distribution.
                    long unphasedStart = Stopwatch.GetTimestamp();
                    string unphasedKey = BuildUnphasedKeyFast(
                        cachedAlleles[i], cachedAlleles[j], keyPrefixes);

                    if (!unphasedGroups.TryGetValue(
                            unphasedKey,
                            out UnphasedGenotypeAccumulator? accumulator))
                    {
                        accumulator = new UnphasedGenotypeAccumulator
                        {
                            Key = unphasedKey
                        };
                        unphasedGroups[unphasedKey] = accumulator;
                    }

                    accumulator.FrequencySum += pairFrequency;
                    accumulator.CompatiblePhasedDiplotypeCount++;

                    bool qualifiesAsRepresentative =
                        accumulator.RepresentativeDiplotype == null ||
                        pairFrequency > accumulator.RepresentativeDiplotype.FreqDip;

                    // Allocate a result only if it will actually be retained.
                    // The same instance is reused if both rankings need it.
                    if (qualifiesForPhasedTop || qualifiesAsRepresentative)
                    {
                        var result = new DiplotypeResult
                        {
                            TxID = input.TxID,
                            Ethnicity = input.Ethnicity,
                            PatType = input.PatType,
                            H1 = h1,
                            H2 = h2,
                            MismatchCount = mismatch,
                            NumberInputAlleles = inputAlleleCount
                        };

                        if (qualifiesForPhasedTop)
                            InsertTop(topPhased, result, phasedKeep);

                        if (qualifiesAsRepresentative)
                            accumulator.RepresentativeDiplotype = result;
                    }
                    unphasedTicks += Stopwatch.GetTimestamp() - unphasedStart;
                }
            }
            loopTimer.Stop();
            TimingLog($"PAIR SEARCH DONE seconds={loopTimer.Elapsed.TotalSeconds:F3} evaluated={evaluatedPairs:N0} accepted={acceptedPairs:N0} uniqueGenotypes={unphasedGroups.Count:N0} unphasedSeconds={unphasedTicks * 1.0 / Stopwatch.Frequency:F3}");
            var finalizationTimer = Stopwatch.StartNew();

            var topUnphasedAccumulators =
                unphasedGroups.Values
                    .OrderByDescending(x => x.FrequencySum)
                    .ThenBy(
                        x => x.Key,
                        StringComparer.OrdinalIgnoreCase)
                    .Take(unphasedKeep)
                    .ToList();

            double top15UnphasedFrequencySum =
                topUnphasedAccumulators.Sum(x => x.FrequencySum);

            var topUnphased = new List<UnphasedGenotypeResult>();

            for (int index = 0;
                 index < topUnphasedAccumulators.Count;
                 index++)
            {
                var accumulator = topUnphasedAccumulators[index];

                topUnphased.Add(new UnphasedGenotypeResult
                {
                    TxID = input.TxID,
                    Ethnicity = input.Ethnicity,
                    Rank = index + 1,

                    UnphasedGenotype = accumulator.Key,

                    UnphasedGenotypeFrequency =
                        accumulator.FrequencySum,

                    CompatiblePhasedDiplotypeCount =
                        accumulator.CompatiblePhasedDiplotypeCount,

                    PercentOfTop15Unphased =
                        top15UnphasedFrequencySum > 0
                            ? accumulator.FrequencySum /
                              top15UnphasedFrequencySum * 100.0
                            : 0.0,

                    RepresentativeDiplotype =
                        accumulator.RepresentativeDiplotype
                });
            }

            // Retain only the aggregated frequency for each genotype.
            // No individual phase lists are retained.
            var frequencyLookup = unphasedGroups.ToDictionary(
                x => x.Key,
                x => x.Value.FrequencySum,
                StringComparer.OrdinalIgnoreCase);

            finalizationTimer.Stop();
            TimingLog($"FINALIZATION seconds={finalizationTimer.Elapsed.TotalSeconds:F3}");
            return new ImputationCandidateSet
            {
                Best = topPhased.FirstOrDefault(),
                Top15 = topPhased,
                Top15Unphased = topUnphased,
                UnphasedFrequencyByKey = frequencyLookup
            };
        } // End FindRankedPhasedAndUnphasedResults()

        private static void InsertTop(
            List<DiplotypeResult> top,
            DiplotypeResult candidate,
            int keep)
        {
            // Find the first existing record whose frequency is below
            // the new candidate's frequency.
            int insertionIndex =
                top.FindIndex(
                    existing =>
                        candidate.FreqDip >
                        existing.FreqDip);


            if (insertionIndex < 0)
            {
                // Candidate belongs at the end.
                top.Add(candidate);
            }
            else
            {
                top.Insert(
                    insertionIndex,
                    candidate);
            }


            // Retain only the requested number of records.
            if (top.Count > keep)
            {
                top.RemoveAt(
                    top.Count - 1);
            }
        }


        // Private fast path for the millions of pairwise genotype keys.
        // Exactly the same nine-locus string as BuildUnphasedKey, including
        // SearchOrder, separators and ordinal-ignore-case allele ordering.
        private static string BuildUnphasedKeyFast(
            string[] first, string[] second, string[] prefixes)
        {
            var builder = new StringBuilder(220);
            for (int locusIndex = 0; locusIndex < prefixes.Length; locusIndex++)
            {
                if (locusIndex != 0) builder.Append('|');
                builder.Append(prefixes[locusIndex]);
                string a = first[locusIndex];
                string b = second[locusIndex];
                if (StringComparer.OrdinalIgnoreCase.Compare(a, b) <= 0)
                    builder.Append(a).Append('/').Append(b);
                else
                    builder.Append(b).Append('/').Append(a);
            }
            return builder.ToString();
        }

        public static string BuildUnphasedKey(
            DiplotypeResult diplotype,
            List<string> loci)
        {
            return string.Join(
                "|",
                loci.Select(
                    locus =>
                    {
                        string allele1 =
                            diplotype.H1.Alleles.TryGetValue(
                                locus,
                                out var h1Allele)
                                ? h1Allele
                                : "";


                        string allele2 =
                            diplotype.H2.Alleles.TryGetValue(
                                locus,
                                out var h2Allele)
                                ? h2Allele
                                : "";


                        var sortedAlleles =
                            new[] { allele1, allele2 }
                                .OrderBy(
                                    allele => allele,
                                    StringComparer.OrdinalIgnoreCase);


                        return
                            $"{locus}=" +
                            string.Join(
                                "/",
                                sortedAlleles);
                    }));
        }


        private static string CanonicalPairKey(
            DiplotypeResult diplotype,
            List<string> loci)
        {
            string haplotype1 =
                HaplotypeText(
                    diplotype.H1.Alleles,
                    loci);


            string haplotype2 =
                HaplotypeText(
                    diplotype.H2.Alleles,
                    loci);


            return string.Compare(
                haplotype1,
                haplotype2,
                StringComparison.OrdinalIgnoreCase)
            <=
            0
                ? haplotype1 +
                  "||" +
                  haplotype2

                : haplotype2 +
                  "||" +
                  haplotype1;
        }


        public static string HaplotypeText(
            IReadOnlyDictionary<string, string> alleles,
            IEnumerable<string> loci)
        {
            return string.Join(
                "~",
                loci.Select(
                    locus =>
                        alleles.TryGetValue(
                            locus,
                            out var allele)
                            ? allele
                            : ""));
        }



        private int CalculateMismatchOneField(InputRecord input, Haplotype h1, Haplotype h2, int stopIfExceeds)
        {
            // Match-to-input should only be checked for loci actually used in imputation
            int mismatches = 0;

            foreach (var locus in SearchOrder)
            {
                if (!UseLocus.ContainsKey(locus) || !UseLocus[locus]) continue;
                if (!input.Loci.ContainsKey(locus)) continue;

                var inputAlleles = input.Loci[locus];

                string a1 = h1.Alleles.ContainsKey(locus) ? OneField(h1.Alleles[locus]) : "";
                string a2 = h2.Alleles.ContainsKey(locus) ? OneField(h2.Alleles[locus]) : "";

                foreach (var allele in inputAlleles)
                {
                    if (string.IsNullOrWhiteSpace(allele)) continue;

                    var x = OneField(allele);

                    if (!(x == a1 || x == a2))
                    {
                        mismatches++;

                        // ✅ NEW:
                        // if this pair is already worse than the current best, stop evaluating it
                        if (mismatches > stopIfExceeds)
                            return mismatches;
                    }
                }
            }

            return mismatches;
        }


        private static string OneField(string allele)
        {
            if (string.IsNullOrWhiteSpace(allele)) return "";
            int idx = allele.IndexOf(':');
            return idx >= 0 ? allele.Substring(0, idx) : allele;
        }

        private static int CountInputAlleles(InputRecord input)
        {
            return input.Loci.Values.Sum(arr => arr.Count(a => !string.IsNullOrWhiteSpace(a)));
        }
    }
}
