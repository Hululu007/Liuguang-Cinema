"""Seed the station matrix from a full probe or append a targeted recheck."""

import argparse
import csv
from datetime import date
import json
from pathlib import Path


STAGES = ("home", "category", "search", "detail", "play")
COLUMNS = ("repository_id", "repository_name", "site_key", "name", "type", "api", *STAGES, "fidelity_notes", "updated_at")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("probe", type=Path)
    parser.add_argument("--matrix", type=Path, default=Path("docs/项目经验/专题/site-matrix.csv"))
    parser.add_argument("--date", type=date.fromisoformat, required=True)
    parser.add_argument("--note", default="")
    parser.add_argument("--repository-id", default="")
    parser.add_argument("--repository-name", default="")
    args = parser.parse_args()

    try:
        report = args.probe.resolve().relative_to(Path.cwd().resolve()).as_posix()
    except ValueError:
        report = args.probe.name
    rows = {}
    if args.matrix.exists():
        with args.matrix.open(encoding="utf-8-sig", newline="") as source:
            for row in csv.DictReader(source):
                row.setdefault("repository_id", "legacy")
                row.setdefault("repository_name", "历史未标记仓库")
                rows[(row["repository_id"], row["site_key"])] = row
        backup = args.probe.with_name(f"{args.matrix.name}.before.bak")
        if not backup.exists():
            with backup.open("xb") as target:
                target.write(args.matrix.read_bytes())

    records = [json.loads(line) for line in args.probe.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    for record in sorted(records, key=lambda row: (row["Type"] == "live", row["Key"])):
        key = record["Key"]
        repository_id = args.repository_id or record.get("RepositoryId") or record.get("RepositoryFingerprint") or "legacy"
        repository_name = args.repository_name or record.get("Repository") or "历史未标记仓库"
        identity = (repository_id, key)
        notes = [record["Implementation"]]
        notes += [f"{stage}：{record[stage.title()]['Summary']}" for stage in STAGES]
        notes += [f"证据 {report}"]
        if args.note:
            notes.append(args.note)
        statuses = {stage: record[stage.title()]["Status"] for stage in STAGES}
        # Current evidence replaces current status, including blocked/empty rechecks.
        # Historical PASS must never mask a new failure or unresolved request.
        rows[identity] = dict(zip(COLUMNS[:6], (repository_id, repository_name, key, record["Name"], record["Type"], record["Api"])),
                        **statuses, fidelity_notes=" ｜ ".join(notes), updated_at=args.date.isoformat())

    temporary = args.matrix.with_suffix(".csv.tmp")
    with temporary.open("w", encoding="utf-8-sig", newline="") as target:
        writer = csv.DictWriter(target, fieldnames=COLUMNS)
        writer.writeheader()
        writer.writerows(rows.values())
    temporary.replace(args.matrix)


if __name__ == "__main__":
    main()
