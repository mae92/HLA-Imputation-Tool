using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualBasic.FileIO;

namespace HLAImputation.Services
{
    public sealed class AlleleToSerologyService
    {
        private sealed class Mapping
        {
            public HashSet<string> Antigens { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public bool HasConflict { get; set; }
        }

        private readonly Dictionary<string, Mapping> _exact =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Mapping> _twoField =
            new(StringComparer.OrdinalIgnoreCase);

        public string ReferenceFileName { get; }

        public AlleleToSerologyService(string csvPath)
        {
            if (!File.Exists(csvPath))
                throw new FileNotFoundException(
                    "Serology reference CSV was not found.",
                    csvPath);

            ReferenceFileName = Path.GetFileName(csvPath);

            using var parser = new TextFieldParser(csvPath);

            parser.TextFieldType = FieldType.Delimited;
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;

            if (parser.EndOfData)
                throw new InvalidDataException(
                    "Serology reference CSV is empty.");

            string[] headers = parser.ReadFields()!
                .Select(x => x.Trim().Trim('\uFEFF'))
                .ToArray();

            int alleleIndex = Array.FindIndex(
                headers,
                x => x.Equals(
                    "Allele",
                    StringComparison.OrdinalIgnoreCase));

            int antigenIndex = Array.FindIndex(
                headers,
                x => x.Equals(
                    "Antigen",
                    StringComparison.OrdinalIgnoreCase));

            int conflictIndex = Array.FindIndex(
                headers,
                x => x.Equals(
                    "TwoFieldConflict",
                    StringComparison.OrdinalIgnoreCase));

            if (alleleIndex < 0 ||
                antigenIndex < 0 ||
                conflictIndex < 0)
            {
                throw new InvalidDataException(
                    "The CSV must contain Allele, Antigen, " +
                    "and TwoFieldConflict columns.");
            }

            while (!parser.EndOfData)
            {
                string[]? row = parser.ReadFields();

                if (row == null)
                    continue;

                int maxIndex = Math.Max(
                    alleleIndex,
                    Math.Max(antigenIndex, conflictIndex));

                if (row.Length <= maxIndex)
                    continue;

                string allele = Normalize(row[alleleIndex]);
                string antigen = row[antigenIndex].Trim();

                bool conflict = row[conflictIndex]
                    .Trim()
                    .Equals(
                        "Yes",
                        StringComparison.OrdinalIgnoreCase);

                // Known antigen 0 is a valid null assignment. Prior behavior disabled:
                // if (allele.Length == 0 || antigen.Length == 0 || antigen == "0")
                if (allele.Length == 0 || antigen.Length == 0)
                    continue;

                AddMapping(_exact, allele, antigen, conflict);

                string twoField = ToTwoFieldKey(allele);

                AddMapping(
                    _twoField,
                    twoField,
                    antigen,
                    conflict);
            }

            if (_exact.Count == 0)
                throw new InvalidDataException(
                    "No valid serology mappings were loaded.");
        }

        private static void AddMapping(
            Dictionary<string, Mapping> dictionary,
            string key,
            string antigen,
            bool conflict)
        {
            if (!dictionary.TryGetValue(key, out var mapping))
            {
                mapping = new Mapping();
                dictionary[key] = mapping;
            }

            mapping.Antigens.Add(antigen);
            mapping.HasConflict |= conflict;
        }

        private static string Normalize(string allele)
        {
            string value = (allele ?? "")
                .Trim()
                .ToUpperInvariant()
                .Replace("HLA-", "")
                .Replace(" ", "");

            int star = value.IndexOf('*');
            if (star >= 0)
            {
                string prefix = value.Substring(0, star + 1);
                string[] fields = value.Substring(star + 1).Split(':');
                for (int i = 0; i < fields.Length; i++)
                {
                    // Pad numeric fields only. Do not remove expression suffixes.
                    if (fields[i].Length == 1 && char.IsDigit(fields[i][0]))
                        fields[i] = "0" + fields[i];
                }
                value = prefix + string.Join(":", fields);
            }
            return value;
        }

        private static string ToTwoFieldKey(string allele)
        {
            string value = Normalize(allele);

            if (value.EndsWith("G") ||
                value.EndsWith("P"))
            {
                value = value[..^1];
            }

            int star = value.IndexOf('*');

            if (star < 0)
                return value;

            string gene = value[..star];
            string remainder = value[(star + 1)..];

            string[] fields = remainder.Split(':');

            if (fields.Length < 2)
                return value;

            // Preserve expression suffix when collapsing >2 fields.
            string second = fields[1];
            if (fields.Length > 2)
            {
                string last = fields[^1];
                int suffixStart = last.Length;
                while (suffixStart > 0 && char.IsLetter(last[suffixStart - 1]))
                    suffixStart--;
                if (suffixStart < last.Length)
                    second += last[suffixStart..];
            }
            return gene + "*" + fields[0] + ":" + second;
        }

        public bool TryConvert(
            string allele,
            out string antigen,
            out string reason)
        {
            antigen = "";
            reason = "";

            string key = Normalize(allele);

            if (string.IsNullOrWhiteSpace(key) ||
                key == "DRBX*NNNN")
            {
                reason = "Missing allele";
                return false;
            }

            Mapping? mapping;
            bool isExact = _exact.TryGetValue(key, out mapping);

            if (!isExact)
            {
                _twoField.TryGetValue(
                    ToTwoFieldKey(key),
                    out mapping);
            }

            if (mapping == null)
            {
                reason = "No mapping";
                return false;
            }

            // Zero-antigen rows are retained during loading.
            // Exact unique positive assignments are allowed even when the
            // reference flags conflicts across their two-field family.
            // Fallbacks still require an unconflicted, unique assignment.
            if (mapping.Antigens.Count != 1 ||
                (!isExact && mapping.HasConflict))
            {
                reason = "Ambiguous serology";
                return false;
            }

            antigen = mapping.Antigens.Single();

            return true;
        }
    }
}
