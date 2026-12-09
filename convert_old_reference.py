import csv
from pathlib import Path

INPUT_FILE = Path(
    r"A~C~B~DRB3-4-5~DRB1~DQB1.csv"
)

OUTPUT_FILE = Path(
    r"A-C-B-DRB-DQ_Old_Reference_Compatible.csv"
)

# These are the five ethnicity-frequency columns used by
# FiveEthnicityAverage in the current application.
FREQUENCY_COLUMNS = {
    "AFA": "AFA_freq",
    "API": "API_freq",
    "CAU": "CAU_freq",
    "HIS": "HIS_freq",
    "NAM": "NAM_freq",
}

OUTPUT_HEADERS = [
    "a",
    "c",
    "b",
    "drb345",
    "drb1",
    "dqa1",
    "dqb1",
    "dpa1",
    "dpb1",
    "AFA",
    "API",
    "CAU",
    "HIS",
    "NAM",
]


def clean_allele(value):
    if value is None:
        return ""

    value = value.strip()

    # Normalize the old lowercase g suffix to uppercase G.
    if value.endswith("g"):
        value = value[:-1] + "G"

    return value


def clean_frequency(value):
    if value is None:
        return "0"

    value = value.strip()

    if value == "" or value.upper() == "NA":
        return "0"

    try:
        return format(float(value), ".14g")
    except ValueError:
        return "0"


with INPUT_FILE.open(
    "r",
    encoding="utf-8-sig",
    newline=""
) as source:

    reader = csv.DictReader(source)

    if reader.fieldnames is None:
        raise RuntimeError(
            "The input CSV does not contain a header row."
        )

    required_source_columns = [
        "A",
        "C",
        "B",
        "DRB3-4-5",
        "DRB1",
        "DQB1",
        *FREQUENCY_COLUMNS.values(),
    ]

    missing_columns = [
        column
        for column in required_source_columns
        if column not in reader.fieldnames
    ]

    if missing_columns:
        raise RuntimeError(
            "Required columns are missing from the old reference: "
            + ", ".join(missing_columns)
        )

    with OUTPUT_FILE.open(
        "w",
        encoding="utf-8",
        newline=""
    ) as destination:

        writer = csv.DictWriter(
            destination,
            fieldnames=OUTPUT_HEADERS,
            extrasaction="ignore"
        )

        writer.writeheader()

        row_count = 0

        for source_row in reader:
            output_row = {
                "a": clean_allele(source_row["A"]),
                "c": clean_allele(source_row["C"]),
                "b": clean_allele(source_row["B"]),
                "drb345": clean_allele(
                    source_row["DRB3-4-5"]
                ),
                "drb1": clean_allele(
                    source_row["DRB1"]
                ),

                # These loci do not exist in the older reference.
                "dqa1": "",

                "dqb1": clean_allele(
                    source_row["DQB1"]
                ),

                "dpa1": "",
                "dpb1": "",
            }

            for output_name, source_name in (
                FREQUENCY_COLUMNS.items()
            ):
                output_row[output_name] = clean_frequency(
                    source_row[source_name]
                )

            writer.writerow(output_row)
            row_count += 1


print(
    f"Converted {row_count:,} reference rows."
)

print(
    f"Output written to:\n{OUTPUT_FILE.resolve()}"
)