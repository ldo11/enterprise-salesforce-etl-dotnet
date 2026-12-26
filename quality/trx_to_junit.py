#!/usr/bin/env python3
"""Convert .NET TRX test results into JUnit XML tagged with [REQ-###][TC-###]."""

from __future__ import annotations

import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def load_mapping(tc_json: Path) -> dict[str, tuple[list[str], str]]:
    data = json.loads(tc_json.read_text(encoding="utf-8"))
    mapping: dict[str, tuple[list[str], str]] = {}
    for tc in data["test_cases"]:
        ref = tc.get("automation_ref", "")
        if ref:
            mapping[ref] = (tc["req_ids"], tc["id"])
    return mapping


def main() -> int:
    if len(sys.argv) != 3:
        print("Usage: trx_to_junit.py <input.trx> <output-junit.xml>", file=sys.stderr)
        return 2
    trx_path, out_path = Path(sys.argv[1]), Path(sys.argv[2])
    mapping = load_mapping(ROOT / "quality" / "test-cases.json")
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    tree = ET.parse(trx_path)
    results = tree.findall(".//t:UnitTestResult", ns)

    suite = ET.Element("testsuite", attrib={"name": "Etl.Tests", "tests": str(len(results))})
    for res in results:
        raw_name = res.attrib.get("testName", "")
        outcome = res.attrib.get("outcome", "Passed")
        matched = None
        for ref, tag in sorted(mapping.items(), key=lambda kv: -len(kv[0])):
            if ref in raw_name:
                matched = tag
                break
        if matched:
            req_prefix = "".join(f"[{r}]" for r in matched[0])
            display_name = f"{req_prefix}[{matched[1]}] {raw_name}"
        else:
            display_name = raw_name
        tc_el = ET.SubElement(
            suite,
            "testcase",
            attrib={"classname": "Etl.Tests", "name": display_name, "time": "0.00"},
        )
        if outcome in {"Failed", "Error", "Timeout"}:
            msg_el = res.find(".//t:ErrorInfo/t:Message", ns)
            ET.SubElement(tc_el, "failure", attrib={"message": msg_el.text if msg_el is not None else outcome})
        elif outcome in {"NotExecuted", "Inconclusive"}:
            ET.SubElement(tc_el, "skipped", attrib={"message": outcome})

    out_path.parent.mkdir(parents=True, exist_ok=True)
    ET.ElementTree(suite).write(out_path, encoding="utf-8", xml_declaration=True)
    print(f"Converted {len(results)} TRX result(s) to {out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
