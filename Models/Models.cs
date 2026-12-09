
using System;
using System.Collections.Generic;
using System.Linq;

namespace HLAImputation.Models
{
    public sealed class InputRecord
    {
        public string TxID { get; set; } = "";
        public string Ethnicity { get; set; } = "";
        public string PatType { get; set; } = "";
        public Dictionary<string, string[]> Loci { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> CleaningNotes { get; set; } = new();
    }

    public sealed class Haplotype
    {
        public string EthnicityFrequencyColumnUsed { get; set; } = "";
        public double Frequency { get; set; }
        public Dictionary<string, string> Alleles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class DiplotypeResult
    {
        public string TxID { get; set; } = "";
        public string Ethnicity { get; set; } = "";
        public string PatType { get; set; } = "";
        public Haplotype H1 { get; set; } = new();
        public Haplotype H2 { get; set; } = new();
        public double FreqH1 => H1.Frequency;
        public double FreqH2 => H2.Frequency;
        public double FreqDip => FreqH1 * FreqH2;
        public int NumberInputAlleles { get; set; }
        public int MismatchCount { get; set; }
        public string EthnicityStrategyUsed { get; set; } = "";
        public string FailureReason { get; set; } = "";
        public bool IsSingleHaplotypeImputation { get; set; }
        public string FinalSelection { get; set; } = "";
    }

    public sealed class ImputationCandidateSet
    {
        public DiplotypeResult? Best { get; set; }

        public List<DiplotypeResult> Top15 { get; set; } = new();

        public List<UnphasedGenotypeResult> Top15Unphased { get; set; } = new();

        // Retains aggregated frequencies, not individual phase records.
        // Required to calculate phase shares even when the corresponding
        // unphased genotype is outside the unphased Top 15.
        public Dictionary<string, double> UnphasedFrequencyByKey
        { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public UnphasedGenotypeResult? BestUnphased =>
            Top15Unphased.FirstOrDefault();

        public double Top15FrequencySum =>
            Top15.Sum(x => x.FreqDip);

        public double Top15UnphasedFrequencySum =>
            Top15Unphased.Sum(x => x.UnphasedGenotypeFrequency);

        public double TopDiplotypePercentOfTop15 =>
            Best != null && Top15FrequencySum > 0
                ? Best.FreqDip / Top15FrequencySum * 100.0
                : 0.0;

        public double UnphasedGenotypeFrequency =>
            BestUnphased?.UnphasedGenotypeFrequency ?? 0.0;

        public int UnphasedCompatibleDiplotypeCount =>
            BestUnphased?.CompatiblePhasedDiplotypeCount ?? 0;

        public double LeadingPhaseSharePercent =>
            BestUnphased?.LeadingPhaseSharePercent ?? 0.0;
    }


    public sealed class UnphasedGenotypeResult
    {
        public string TxID { get; set; } = "";
        public string Ethnicity { get; set; } = "";
        public int Rank { get; set; }

        public string UnphasedGenotype { get; set; } = "";

        public double UnphasedGenotypeFrequency { get; set; }

        public int CompatiblePhasedDiplotypeCount { get; set; }

        public double PercentOfTop15Unphased { get; set; }

        public DiplotypeResult? RepresentativeDiplotype { get; set; }

        // Percentage of this genotype's frequency contributed by
        // its highest-frequency phased configuration.
        public double LeadingPhaseSharePercent =>
            RepresentativeDiplotype != null &&
            UnphasedGenotypeFrequency > 0
                ? RepresentativeDiplotype.FreqDip /
                  UnphasedGenotypeFrequency * 100.0
                : 0.0;
    }

    public sealed class TopDiplotypeExportRow
    {
        public string TxID { get; set; } = "";

        public string Ethnicity { get; set; } = "";

        public int Rank { get; set; }

        public string Haplotype1 { get; set; } = "";

        public string Haplotype2 { get; set; } = "";

        public double Haplotype1Frequency { get; set; }

        public double Haplotype2Frequency { get; set; }

        public double DiplotypeFrequency { get; set; }

        // This row's frequency divided by the sum of the Top-15
        // phased diplotype frequencies.
        public double PercentOfTop15 { get; set; }

        public double PhaseShareOfGenotypePercent { get; set; }

        public int MismatchCount { get; set; }

        public string EthnicityStrategyUsed { get; set; } = "";
    }

    public sealed class TopUnphasedGenotypeExportRow
    {
        public string TxID { get; set; } = "";

        public string Ethnicity { get; set; } = "";

        public int Rank { get; set; }

        public string UnphasedGenotype { get; set; } = "";

        // Sum of all compatible phased diplotype frequencies.
        public double UnphasedGenotypeFrequency { get; set; }

        // This genotype's frequency divided by the sum of the
        // Top-15 unphased genotype frequencies.
        public double PercentOfTop15 { get; set; }

        public double LeadingPhaseSharePercent { get; set; }

        public int CompatiblePhasedDiplotypeCount { get; set; }

        // Highest-frequency phased representation of the genotype.
        public string RepresentativeHaplotype1 { get; set; } = "";

        public string RepresentativeHaplotype2 { get; set; } = "";

        public double RepresentativeDiplotypeFrequency { get; set; }

        public int MismatchCount { get; set; }

        public string EthnicityStrategyUsed { get; set; } = "";
    }

    public sealed class AntigenAccuracyResult
    {
        public int CorrectAllPossible { get; set; }
        public int TotalAllPossible { get; set; }
        public double AccuracyAllPossible => TotalAllPossible == 0 ? 0 : CorrectAllPossible * 100.0 / TotalAllPossible;
        public int CorrectInputObserved { get; set; }
        public int TotalInputObserved { get; set; }
        public double AccuracyInputObserved => TotalInputObserved == 0 ? 0 : CorrectInputObserved * 100.0 / TotalInputObserved;
    }
}

