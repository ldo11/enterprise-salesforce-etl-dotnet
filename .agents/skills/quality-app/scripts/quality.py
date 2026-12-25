#!/usr/bin/env python3
"""Zero-dependency CLI for Quality-app-skill (v1.1).

Subcommands:
  validate  Validate schemas, IDs, cross-file integrity, orphans, stale tests,
            security findings (incl. secret guard), and performance results.
  matrix    Generate a standalone, deterministic, zero-CDN HTML traceability matrix
            with optional Security Findings, Performance Summary, and Flaky panels.
  gates     Enforce quality-gates.json thresholds (coverage, pass rate, orphans,
            security new critical/high, performance budgets/regression, flaky budget).
  flaky     Detect and rank flaky tests from repeated JUnit XML run history.

Exit codes:
  0  Success / all checks and gates passed
  1  Validation, schema, secret-guard, or data integrity failure
  2  Quality gate threshold failure
  3  CLI usage or I/O error
"""

from __future__ import annotations

import argparse
import csv
import html
import json
import math
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path
from typing import Any

EXIT_OK = 0
EXIT_VALIDATION_ERROR = 1
EXIT_GATE_FAILURE = 2
EXIT_IO_ERROR = 3

REQ_TAG_RE = re.compile(r"\[(REQ-\d{3,})\]")
TC_TAG_RE = re.compile(r"\[(TC-\d{3,})\]")
VALID_RESULT_STATUSES = {"pass", "fail", "blocked", "not-run"}
STATUS_PRECEDENCE = {"fail": 4, "blocked": 3, "not-run": 2, "pass": 1}
SEVERITY_RANK = {"critical": 0, "high": 1, "medium": 2, "low": 3, "info": 4}

SECRET_GUARD_RE = re.compile(
    r"(ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|"
    r"sk-[A-Za-z0-9]{20,}|xox[baprs]-[0-9A-Za-z-]{10,}|AIza[0-9A-Za-z_-]{35}|"
    r"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----)"
)
SECRET_TOOLS = {"gitleaks", "trufflehog", "secret-scanner"}
TRIAGE_REQUIRED_STATUSES = {"baseline", "false_positive", "accepted_risk"}

DEFAULT_GATES: dict[str, Any] = {
    "schema_version": "1.1",
    "min_requirement_coverage_pct": 90,
    "min_must_coverage_pct": 100,
    "min_pass_rate_pct": 100,
    "max_failed_tests": 0,
    "max_blocked_tests": 0,
    "max_orphan_requirements": 0,
    "max_orphan_tests": 0,
    "max_quarantined_tests": 2,
    "fail_on_stale_tests": False,
    "require_all_must_verified": True,
    "max_new_critical_security": 0,
    "max_new_high_security": 0,
    "fail_on_perf_threshold_breach": True,
}


def resolve_schemas_dir() -> Path:
    """Resolve schemas/ relative to __file__ (works in both bundled and repo layout)."""
    return Path(__file__).resolve().parent.parent / "schemas"


def _check_type(value: Any, expected: str) -> bool:
    if expected == "object":
        return isinstance(value, dict)
    if expected == "array":
        return isinstance(value, list)
    if expected == "string":
        return isinstance(value, str)
    if expected == "boolean":
        return isinstance(value, bool)
    if expected == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if expected == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool)
    if expected == "null":
        return value is None
    return False


def _resolve_ref(ref: str, root_schema: dict[str, Any]) -> dict[str, Any]:
    if not ref.startswith("#/"):
        raise ValueError(f"Unsupported $ref: {ref}")
    node: Any = root_schema
    for part in ref[2:].split("/"):
        node = node[part]
    return node


def validate_json_schema(
    instance: Any,
    schema: dict[str, Any],
    root_schema: dict[str, Any] | None = None,
    path: str = "$",
) -> list[str]:
    """Validate an instance against the subset of Draft 2020-12 used in schemas/."""
    root = root_schema if root_schema is not None else schema
    errors: list[str] = []

    if "$ref" in schema:
        errors.extend(validate_json_schema(instance, _resolve_ref(schema["$ref"], root), root, path))

    expected_type = schema.get("type")
    if expected_type is not None and not _check_type(instance, expected_type):
        errors.append(f"{path}: expected type '{expected_type}', got '{type(instance).__name__}'")
        return errors

    if "enum" in schema and instance not in schema["enum"]:
        errors.append(f"{path}: value {instance!r} not in allowed enum {schema['enum']}")

    if isinstance(instance, str):
        if "minLength" in schema and len(instance) < schema["minLength"]:
            errors.append(f"{path}: string length {len(instance)} < minLength {schema['minLength']}")
        if "pattern" in schema and re.search(schema["pattern"], instance) is None:
            errors.append(f"{path}: value {instance!r} does not match pattern {schema['pattern']!r}")

    if isinstance(instance, (int, float)) and not isinstance(instance, bool):
        if "minimum" in schema and instance < schema["minimum"]:
            errors.append(f"{path}: value {instance} < minimum {schema['minimum']}")
        if "maximum" in schema and instance > schema["maximum"]:
            errors.append(f"{path}: value {instance} > maximum {schema['maximum']}")

    if isinstance(instance, list):
        if "minItems" in schema and len(instance) < schema["minItems"]:
            errors.append(f"{path}: array length {len(instance)} < minItems {schema['minItems']}")
        if schema.get("uniqueItems"):
            seen: set[str] = set()
            for item in instance:
                key = json.dumps(item, sort_keys=True)
                if key in seen:
                    errors.append(f"{path}: duplicate item {item!r} violates uniqueItems")
                else:
                    seen.add(key)
        item_schema = schema.get("items")
        if item_schema is not None:
            for idx, item in enumerate(instance):
                errors.extend(validate_json_schema(item, item_schema, root, f"{path}[{idx}]"))

    if isinstance(instance, dict):
        for req_key in schema.get("required", []):
            if req_key not in instance:
                errors.append(f"{path}: missing required property '{req_key}'")
        props = schema.get("properties", {})
        addl = schema.get("additionalProperties", True)
        for key, val in instance.items():
            if key in props:
                errors.extend(validate_json_schema(val, props[key], root, f"{path}.{key}"))
            elif addl is False:
                errors.append(f"{path}: unexpected property '{key}'")
            elif isinstance(addl, dict):
                errors.extend(validate_json_schema(val, addl, root, f"{path}.{key}"))

    return errors


def load_json_file(path: Path) -> tuple[Any | None, str | None]:
    try:
        raw = path.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as exc:
        return None, f"{path}: unable to read UTF-8 file ({exc})"
    try:
        return json.loads(raw), None
    except json.JSONDecodeError as exc:
        return None, f"{path}: malformed JSON at line {exc.lineno} col {exc.colno}: {exc.msg}"


def _extract_tags(text: str) -> tuple[set[str], set[str]]:
    return set(REQ_TAG_RE.findall(text)), set(TC_TAG_RE.findall(text))


def _status_from_testcase(tc_elem: ET.Element) -> tuple[str, str]:
    failure = tc_elem.find("failure")
    if failure is not None:
        return "fail", failure.attrib.get("message") or (failure.text or "").strip()
    error = tc_elem.find("error")
    if error is not None:
        return "fail", error.attrib.get("message") or (error.text or "").strip()
    skipped = tc_elem.find("skipped")
    if skipped is not None:
        stype = skipped.attrib.get("type", "")
        smsg = skipped.attrib.get("message", "")
        body = (skipped.text or "").strip()
        if "blocked" in f"{stype} {smsg} {body}".lower():
            return "blocked", smsg or body or stype
        return "not-run", smsg or body or stype
    return "pass", ""


def _iter_junit_testcases(elem: ET.Element, inherited_reqs: set[str]):
    if elem.tag == "testsuite":
        suite_reqs, _ = _extract_tags(elem.attrib.get("name", ""))
        next_reqs = inherited_reqs | suite_reqs
        for child in elem:
            yield from _iter_junit_testcases(child, next_reqs)
    elif elem.tag == "testcase":
        yield elem, inherited_reqs
    else:
        for child in elem:
            yield from _iter_junit_testcases(child, inherited_reqs)


def _parse_junit_file(fpath: Path, rel: str) -> tuple[list[dict[str, Any]], list[str]]:
    records: list[dict[str, Any]] = []
    errors: list[str] = []
    try:
        tree = ET.parse(fpath)
    except (ET.ParseError, OSError, UnicodeDecodeError) as exc:
        return [], [f"results/{rel}: malformed JUnit XML ({exc})"]
    for tc_elem, suite_reqs in _iter_junit_testcases(tree.getroot(), set()):
        name = tc_elem.attrib.get("name", "")
        classname = tc_elem.attrib.get("classname", "")
        reqs, tcs = _extract_tags(f"{name} {classname}")
        reqs |= suite_reqs
        props = tc_elem.find("properties")
        if props is not None:
            for prop in props.findall("property"):
                pname = prop.attrib.get("name", "").lower()
                pval = prop.attrib.get("value", "")
                preqs, ptcs = _extract_tags(pval)
                reqs |= preqs
                tcs |= ptcs
                if pname in {"req_id", "req", "requirement"} and re.fullmatch(r"REQ-\d{3,}", pval.strip()):
                    reqs.add(pval.strip())
                if pname in {"req_ids", "requirements"}:
                    for item_tag in re.split(r"[\s,;]+", pval.strip()):
                        if re.fullmatch(r"REQ-\d{3,}", item_tag):
                            reqs.add(item_tag)
                if pname in {"tc_id", "tc", "test_case"} and re.fullmatch(r"TC-\d{3,}", pval.strip()):
                    tcs.add(pval.strip())
                if pname in {"tc_ids", "test_cases"}:
                    for item_tag in re.split(r"[\s,;]+", pval.strip()):
                        if re.fullmatch(r"TC-\d{3,}", item_tag):
                            tcs.add(item_tag)
        status, message = _status_from_testcase(tc_elem)
        duration_ms = 0
        raw_time = tc_elem.attrib.get("time")
        if raw_time:
            try:
                duration_ms = max(0, round(float(raw_time) * 1000))
            except ValueError:
                errors.append(f"results/{rel}: invalid time attribute {raw_time!r} on testcase {name!r}")
        records.append(
            {
                "source": rel,
                "classname": classname,
                "raw_name": name or classname or "<unnamed>",
                "tc_ids": sorted(tcs),
                "req_ids": sorted(reqs),
                "status": status,
                "duration_ms": duration_ms,
                "message": message,
            }
        )
    return records, errors


def _normalize_k6_summary(data: dict[str, Any], rel: str) -> dict[str, Any] | None:
    metrics = data.get("metrics")
    if not isinstance(metrics, dict):
        return None
    reqs_m = metrics.get("http_reqs", {})
    dur_m = metrics.get("http_req_duration", {})
    fail_m = metrics.get("http_req_failed", {})
    vus_m = metrics.get("vus_max") or metrics.get("vus") or {}

    def _val(m: Any, key: str, default: float = 0.0) -> float:
        if not isinstance(m, dict):
            return default
        inner = m.get("values") if isinstance(m.get("values"), dict) else m
        raw = inner.get(key, default)
        return float(raw) if isinstance(raw, (int, float)) and not isinstance(raw, bool) else default

    count = int(round(_val(reqs_m, "count", 0)))
    rps = round(_val(reqs_m, "rate", 0.0), 2)
    p95 = round(_val(dur_m, "p(95)", 0.0), 2)
    p99 = round(_val(dur_m, "p(99)", p95), 2)
    err_rate = round(_val(fail_m, "rate", 0.0) * 100.0, 2)
    vus = max(1, int(round(_val(vus_m, "max", _val(vus_m, "value", 1)))))
    dur_s = round(count / rps, 2) if rps > 0 else 0.0

    # Check whether any embedded k6 threshold failed
    passed = True
    for m_obj in metrics.values():
        if isinstance(m_obj, dict) and isinstance(m_obj.get("thresholds"), dict):
            for th in m_obj["thresholds"].values():
                if isinstance(th, dict) and th.get("ok") is False:
                    passed = False
                elif th is False:
                    passed = False

    return {
        "id": f"PERF-K6-{re.sub(r'[^A-Z0-9]+', '-', rel.upper()).strip('-')[:24]}",
        "scenario": f"k6 summary ({rel})",
        "test_type": "smoke" if "smoke" in rel.lower() else "load",
        "tool": "k6",
        "environment": "ci-ephemeral",
        "vus": vus,
        "duration_s": dur_s,
        "metrics": {
            "requests_total": count,
            "rps": rps,
            "p95_ms": p95,
            "p99_ms": p99,
            "error_rate_pct": min(100.0, max(0.0, err_rate)),
        },
        "thresholds_passed": passed,
        "_source": rel,
    }


def _parse_jtl_csv(fpath: Path, rel: str) -> tuple[dict[str, Any] | None, list[str]]:
    try:
        raw = fpath.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as exc:
        return None, [f"results/{rel}: unable to read JTL CSV ({exc})"]
    reader = csv.DictReader(raw.splitlines())
    if not reader.fieldnames or "elapsed" not in reader.fieldnames:
        return None, [f"results/{rel}: JTL CSV missing required 'elapsed' column"]
    elapsed: list[float] = []
    timestamps: list[float] = []
    errors_count = 0
    for row in reader:
        try:
            elapsed.append(float(row["elapsed"]))
        except (TypeError, ValueError):
            continue
        ts_raw = row.get("timeStamp")
        if ts_raw:
            try:
                timestamps.append(float(ts_raw))
            except ValueError:
                pass
        if str(row.get("success", "true")).strip().lower() not in {"true", "1"}:
            errors_count += 1
    if not elapsed:
        return None, [f"results/{rel}: JTL CSV contained no numeric samples"]
    elapsed.sort()

    def percentile(vals: list[float], p: float) -> float:
        idx = max(0, min(len(vals) - 1, math.ceil((p / 100.0) * len(vals)) - 1))
        return round(vals[idx], 2)

    dur_s = round((max(timestamps) - min(timestamps)) / 1000.0, 2) if len(timestamps) >= 2 else round(sum(elapsed) / 1000.0, 2)
    rps = round(len(elapsed) / dur_s, 2) if dur_s > 0 else float(len(elapsed))
    err_pct = round((errors_count / len(elapsed)) * 100.0, 2)
    return (
        {
            "id": f"PERF-JTL-{re.sub(r'[^A-Z0-9]+', '-', rel.upper()).strip('-')[:24]}",
            "scenario": f"JMeter JTL ({rel})",
            "test_type": "smoke" if "smoke" in rel.lower() else "load",
            "tool": "jmeter",
            "environment": "local",
            "vus": 1,
            "duration_s": max(0.0, dur_s),
            "metrics": {
                "requests_total": len(elapsed),
                "rps": rps,
                "p95_ms": percentile(elapsed, 95),
                "p99_ms": percentile(elapsed, 99),
                "error_rate_pct": err_pct,
            },
            "thresholds_passed": errors_count == 0,
            "_source": rel,
        },
        [],
    )


def _parse_sarif_file(fpath: Path, rel: str) -> tuple[list[dict[str, Any]], list[str]]:
    data, err = load_json_file(fpath)
    if err:
        return [], [err]
    if not isinstance(data, dict) or not isinstance(data.get("runs"), list):
        return [], [f"results/{rel}: invalid SARIF file (expected object with 'runs' array)"]
    out: list[dict[str, Any]] = []
    for run in data["runs"]:
        if not isinstance(run, dict):
            continue
        driver = ((run.get("tool") or {}).get("driver") or {})
        tool_name = str(driver.get("name", "manual")).lower()
        mapped_tool = "manual"
        for candidate in ("semgrep", "codeql", "gitleaks", "trivy", "zap"):
            if candidate in tool_name:
                mapped_tool = candidate
                break
        is_redacted_scanner = mapped_tool in SECRET_TOOLS or any(k in tool_name for k in SECRET_TOOLS)
        rule_meta: dict[str, dict[str, Any]] = {}
        for r in driver.get("rules", []) or []:
            if isinstance(r, dict) and isinstance(r.get("id"), str):
                rule_meta[r["id"]] = r

        for idx, item in enumerate(run.get("results", []) or [], start=1):
            if not isinstance(item, dict):
                continue
            rule_id = str(item.get("ruleId", "sarif-rule"))
            level = str(item.get("level", "warning")).lower()
            severity_map = {"error": "high", "warning": "medium", "note": "low", "none": "info"}
            severity = severity_map.get(level, "medium")
            meta = rule_meta.get(rule_id, {})
            tags = ((meta.get("properties") or {}).get("tags") or [])
            cwe = "CWE-UNMAPPED"
            owasp = "OWASP-UNMAPPED"
            for t in tags:
                m_cwe = re.search(r"CWE-[1-9]\d*", str(t), flags=re.IGNORECASE)
                if m_cwe:
                    cwe = m_cwe.group(0).upper()
                if "owasp" in str(t).lower():
                    owasp = str(t)
            sec_sev = str((meta.get("properties") or {}).get("security-severity", "")).strip()
            if sec_sev:
                try:
                    score = float(sec_sev)
                    if score >= 9.0:
                        severity = "critical"
                    elif score >= 7.0:
                        severity = "high"
                    elif score >= 4.0:
                        severity = "medium"
                    else:
                        severity = "low"
                except ValueError:
                    pass
            locs = item.get("locations") or []
            file_uri = "N/A (runtime)"
            line_no: int | None = None
            snippet_text = ""
            if locs and isinstance(locs[0], dict):
                phys = locs[0].get("physicalLocation") or {}
                file_uri = str((phys.get("artifactLocation") or {}).get("uri", file_uri))
                region = phys.get("region") or {}
                ln = region.get("startLine")
                if isinstance(ln, int) and ln >= 1:
                    line_no = ln
                snippet_text = str((region.get("snippet") or {}).get("text", ""))
            msg = str((item.get("message") or {}).get("text", "SARIF finding"))
            needs_redaction = (
                is_redacted_scanner
                or "secret" in rule_id.lower()
                or bool(SECRET_GUARD_RE.search(msg))
                or bool(SECRET_GUARD_RE.search(snippet_text))
                or bool(SECRET_GUARD_RE.search(rule_id))
            )
            safe_rule_id = "redacted-scanner-rule" if SECRET_GUARD_RE.search(rule_id) else rule_id
            if needs_redaction:
                evidence = "[REDACTED secret-scanner finding — see rule_id and file:line]"
                title = f"Secret detected ({safe_rule_id})"
            else:
                evidence = msg
                title = f"{safe_rule_id}: {msg[:80]}"
            out.append(
                {
                    "id": f"SEC-SARIF-{idx:03d}",
                    "title": title,
                    "severity": severity,
                    "source_tool": mapped_tool,
                    "rule_id": safe_rule_id,
                    "cwe": cwe,
                    "owasp": owasp,
                    "file": file_uri,
                    "line": line_no,
                    "evidence": evidence,
                    "exploitability": "high" if severity in {"critical", "high"} else "medium",
                    "remediation": f"Review and remediate rule {safe_rule_id}; verify fix with a [REQ-###][TC-###] regression test.",
                    "status": "open",
                    "_source": rel,
                }
            )
    return out, []


def ingest_results(results_dir: Path) -> tuple[list[dict[str, Any]], list[str]]:
    """Ingest JUnit XML and optional JSON test execution results (backward-compatible helper)."""
    records, _, _, errors = _ingest_all_results(results_dir)
    return records, errors


def _ingest_all_results(
    results_dir: Path,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], list[dict[str, Any]], list[str]]:
    """Ingest *.xml, *.json (test results or k6 summary), *.sarif, and *.jtl in sorted order."""
    records: list[dict[str, Any]] = []
    sarif_findings: list[dict[str, Any]] = []
    perf_imported: list[dict[str, Any]] = []
    errors: list[str] = []
    if not results_dir.exists():
        return records, sarif_findings, perf_imported, errors
    if not results_dir.is_dir():
        return records, sarif_findings, perf_imported, [f"{results_dir}: results path is not a directory"]

    files = sorted(
        (p for p in results_dir.rglob("*") if p.is_file() and p.suffix.lower() in {".xml", ".json", ".sarif", ".jtl"}),
        key=lambda p: p.relative_to(results_dir).as_posix(),
    )
    for fpath in files:
        rel = fpath.relative_to(results_dir).as_posix()
        suffix = fpath.suffix.lower()
        if suffix == ".xml":
            recs, errs = _parse_junit_file(fpath, rel)
            records.extend(recs)
            errors.extend(errs)
        elif suffix == ".sarif":
            sfindings, errs = _parse_sarif_file(fpath, rel)
            sarif_findings.extend(sfindings)
            errors.extend(errs)
        elif suffix == ".jtl":
            prun, errs = _parse_jtl_csv(fpath, rel)
            if prun:
                perf_imported.append(prun)
            errors.extend(errs)
        elif suffix == ".json":
            data, err = load_json_file(fpath)
            if err:
                errors.append(err)
                continue
            if isinstance(data, dict) and isinstance(data.get("metrics"), dict) and "http_reqs" in data["metrics"]:
                k6_run = _normalize_k6_summary(data, rel)
                if k6_run:
                    perf_imported.append(k6_run)
                continue
            if not isinstance(data, dict) or data.get("schema_version") != "1.0" or not isinstance(data.get("results"), list):
                errors.append(f"results/{rel}: JSON results must have schema_version '1.0' and array 'results' (or k6 summary)")
                continue
            for idx, entry in enumerate(data["results"]):
                if not isinstance(entry, dict):
                    errors.append(f"results/{rel}: results[{idx}] must be an object")
                    continue
                tc_id = entry.get("tc_id")
                status = entry.get("status")
                if not isinstance(tc_id, str) or not re.fullmatch(r"TC-\d{3,}", tc_id):
                    errors.append(f"results/{rel}: results[{idx}].tc_id must match TC-###")
                    continue
                if status not in VALID_RESULT_STATUSES:
                    errors.append(f"results/{rel}: results[{idx}].status {status!r} not in {sorted(VALID_RESULT_STATUSES)}")
                    continue
                raw_reqs = entry.get("req_ids", [])
                if not isinstance(raw_reqs, list) or not all(isinstance(r, str) for r in raw_reqs):
                    errors.append(f"results/{rel}: results[{idx}].req_ids must be an array of strings")
                    continue
                duration_ms = entry.get("duration_ms", 0)
                if not isinstance(duration_ms, (int, float)) or isinstance(duration_ms, bool) or duration_ms < 0:
                    errors.append(f"results/{rel}: results[{idx}].duration_ms must be a non-negative number")
                    continue
                records.append(
                    {
                        "source": rel,
                        "classname": "",
                        "raw_name": str(entry.get("runner", "json-result")),
                        "tc_ids": [tc_id],
                        "req_ids": sorted(set(raw_reqs)),
                        "status": status,
                        "duration_ms": round(duration_ms),
                        "message": str(entry.get("message", "")),
                    }
                )
    return records, sarif_findings, perf_imported, errors


def _run_thresholds_passed(run: dict[str, Any]) -> bool:
    if isinstance(run.get("thresholds_passed"), bool):
        return run["thresholds_passed"]
    th = run.get("thresholds") or {}
    met = run.get("metrics") or {}
    if "max_p95_ms" in th and met.get("p95_ms", 0) > th["max_p95_ms"]:
        return False
    if "max_p99_ms" in th and "p99_ms" in met and met["p99_ms"] > th["max_p99_ms"]:
        return False
    if "max_error_rate_pct" in th and met.get("error_rate_pct", 0) > th["max_error_rate_pct"]:
        return False
    if "min_rps" in th and met.get("rps", 0) < th["min_rps"]:
        return False
    return True


def _perf_regression_pct(run: dict[str, Any]) -> float | None:
    base = (run.get("baseline") or {}).get("p95_ms")
    cur = (run.get("metrics") or {}).get("p95_ms")
    if isinstance(base, (int, float)) and base > 0 and isinstance(cur, (int, float)):
        return round(((cur - base) / base) * 100.0, 1)
    return None


def _normalize_failure_sig(msg: str) -> str:
    s = msg.strip().splitlines()[0] if msg.strip() else "failure"
    s = re.sub(r"\b\d+ms\b|\b\d+(\.\d+)?s\b", "<N>ms", s)
    s = re.sub(r"\b[0-9a-f]{8}-[0-9a-f-]{27}\b", "<UUID>", s, flags=re.IGNORECASE)
    s = re.sub(r"\b\d{3,}\b", "<N>", s)
    return s[:120]


def analyze_flaky_history(history_dir: Path, quality_dir: Path | None = None) -> dict[str, Any]:
    """Ingest repeated JUnit XML runs sorted by path and rank flaky tests by flip rate."""
    if not history_dir.is_dir():
        return {"ok": False, "io_error": True, "errors": [f"{history_dir}: history directory does not exist"]}

    xml_files = sorted(
        (p for p in history_dir.rglob("*.xml") if p.is_file()),
        key=lambda p: p.relative_to(history_dir).as_posix(),
    )
    if not xml_files:
        return {"ok": False, "io_error": True, "errors": [f"{history_dir}: no JUnit XML files found"]}

    tc_req_lookup: dict[str, list[str]] = {}
    if quality_dir and (quality_dir / "test-cases.json").is_file():
        tc_data, _ = load_json_file(quality_dir / "test-cases.json")
        if isinstance(tc_data, dict):
            for tc in tc_data.get("test_cases", []) or []:
                if isinstance(tc, dict) and isinstance(tc.get("id"), str):
                    tc_req_lookup[tc["id"]] = sorted(tc.get("req_ids", []) or [])

    per_test: dict[str, dict[str, Any]] = {}
    errors: list[str] = []
    for fpath in xml_files:
        rel = fpath.relative_to(history_dir).as_posix()
        recs, errs = _parse_junit_file(fpath, rel)
        errors.extend(errs)
        per_run: dict[str, dict[str, Any]] = {}
        for rec in recs:
            key = f"{rec['classname']}::{rec['raw_name']}" if rec["classname"] else rec["raw_name"]
            cur = per_run.get(key)
            if cur is None:
                per_run[key] = {
                    "req_ids": set(rec["req_ids"]),
                    "tc_ids": set(rec["tc_ids"]),
                    "status": rec["status"],
                    "fail_messages": [rec["message"]] if rec["status"] == "fail" else [],
                }
            else:
                cur["req_ids"].update(rec["req_ids"])
                cur["tc_ids"].update(rec["tc_ids"])
                if STATUS_PRECEDENCE[rec["status"]] > STATUS_PRECEDENCE[cur["status"]]:
                    cur["status"] = rec["status"]
                if rec["status"] == "fail":
                    cur["fail_messages"].append(rec["message"])

        for key, run_item in per_run.items():
            entry = per_test.setdefault(
                key,
                {
                    "test_key": key,
                    "req_ids": set(),
                    "tc_ids": set(),
                    "outcomes": [],
                    "fail_sigs": Counter(),
                },
            )
            entry["req_ids"].update(run_item["req_ids"])
            entry["tc_ids"].update(run_item["tc_ids"])
            for tid in run_item["tc_ids"]:
                entry["req_ids"].update(tc_req_lookup.get(tid, []))
            entry["outcomes"].append(run_item["status"])
            for fmsg in run_item["fail_messages"]:
                entry["fail_sigs"][_normalize_failure_sig(fmsg)] += 1

    tests_out: list[dict[str, Any]] = []
    flaky_count = 0
    stable_pass = 0
    stable_fail = 0
    for key in sorted(per_test):
        entry = per_test[key]
        outcomes = entry["outcomes"]
        exec_outcomes = [o for o in outcomes if o in {"pass", "fail"}]
        passed = sum(1 for o in outcomes if o == "pass")
        failed = sum(1 for o in outcomes if o == "fail")
        skipped = sum(1 for o in outcomes if o in {"not-run", "blocked"})
        flips = sum(1 for i in range(1, len(exec_outcomes)) if exec_outcomes[i] != exec_outcomes[i - 1])
        flip_rate = round((flips / (len(exec_outcomes) - 1)) * 100.0, 1) if len(exec_outcomes) >= 2 else 0.0

        if passed > 0 and failed > 0:
            verdict = "flaky"
            flaky_count += 1
        elif failed > 0 and passed == 0:
            verdict = "stable-fail"
            stable_fail += 1
        elif passed > 0 and failed == 0:
            verdict = "stable-pass"
            stable_pass += 1
        else:
            verdict = "inconclusive"

        clusters = [{"signature": sig, "count": cnt} for sig, cnt in sorted(entry["fail_sigs"].items(), key=lambda kv: (-kv[1], kv[0]))]
        tests_out.append(
            {
                "test_key": key,
                "req_ids": sorted(entry["req_ids"]),
                "tc_ids": sorted(entry["tc_ids"]),
                "verdict": verdict,
                "runs": len(outcomes),
                "passed": passed,
                "failed": failed,
                "skipped": skipped,
                "flips": flips,
                "flip_rate_pct": flip_rate,
                "outcomes": outcomes,
                "failure_clusters": clusters,
            }
        )

    verdict_rank = {"flaky": 0, "stable-fail": 1, "inconclusive": 2, "stable-pass": 3}
    tests_out.sort(key=lambda t: (verdict_rank[t["verdict"]], -t["flip_rate_pct"], -t["failed"], t["test_key"]))
    total = len(tests_out)
    return {
        "ok": len(errors) == 0,
        "io_error": False,
        "schema_version": "1.1",
        "runs_analyzed": len(xml_files),
        "summary": {
            "total_tests": total,
            "flaky_count": flaky_count,
            "stable_pass_count": stable_pass,
            "stable_fail_count": stable_fail,
            "flaky_rate_pct": round((flaky_count / total) * 100.0, 1) if total > 0 else 0.0,
        },
        "tests": tests_out,
        "errors": errors,
    }


def _load_and_analyze(
    quality_dir: Path,
    results_dir: Path | None = None,
    allow_orphans: bool = False,
) -> dict[str, Any]:
    """Load specs + results + security + perf + flaky, validate integrity, compute metrics."""
    errors: list[str] = []
    warnings: list[str] = []
    orphan_reqs: list[str] = []
    orphan_tests: list[str] = []
    stale_tcs: list[str] = []

    if not quality_dir.is_dir():
        return {
            "ok": False,
            "io_error": True,
            "project": quality_dir.name,
            "errors": [f"{quality_dir}: directory does not exist"],
            "warnings": [],
            "orphan_requirements": [],
            "orphan_tests": [],
            "stale_test_cases": [],
            "metrics": {},
            "req_rows": [],
            "tc_by_id": {},
            "tc_results": {},
            "security_findings": [],
            "perf_runs": [],
            "flaky_report": None,
        }

    schemas_dir = resolve_schemas_dir()
    schemas: dict[str, dict[str, Any]] = {}
    for sname in ("requirements", "test-cases", "quality-gates", "security-findings", "perf-results"):
        sdata, serr = load_json_file(schemas_dir / f"{sname}.schema.json")
        if serr:
            return {
                "ok": False,
                "io_error": True,
                "project": quality_dir.name,
                "errors": [serr],
                "warnings": [],
                "orphan_requirements": [],
                "orphan_tests": [],
                "stale_test_cases": [],
                "metrics": {},
                "req_rows": [],
                "tc_by_id": {},
                "tc_results": {},
                "security_findings": [],
                "perf_runs": [],
                "flaky_report": None,
            }
        schemas[sname] = sdata

    req_data, err = load_json_file(quality_dir / "requirements.json")
    if err:
        errors.append(err)
    else:
        errors.extend(f"requirements.json: {e}" for e in validate_json_schema(req_data, schemas["requirements"]))

    tc_data, err = load_json_file(quality_dir / "test-cases.json")
    if err:
        errors.append(err)
    else:
        errors.extend(f"test-cases.json: {e}" for e in validate_json_schema(tc_data, schemas["test-cases"]))

    gates_path = quality_dir / "quality-gates.json"
    if gates_path.exists():
        gdata, gerr = load_json_file(gates_path)
        if gerr:
            errors.append(gerr)
        else:
            errors.extend(f"quality-gates.json: {e}" for e in validate_json_schema(gdata, schemas["quality-gates"]))

    project = req_data.get("project", quality_dir.name) if isinstance(req_data, dict) else quality_dir.name
    reqs_list = req_data.get("requirements", []) if isinstance(req_data, dict) else []
    tcs_list = tc_data.get("test_cases", []) if isinstance(tc_data, dict) else []

    req_by_id: dict[str, dict[str, Any]] = {}
    for req in reqs_list if isinstance(reqs_list, list) else []:
        if not isinstance(req, dict) or not isinstance(req.get("id"), str):
            continue
        rid = req["id"]
        if rid in req_by_id:
            errors.append(f"requirements.json: duplicate requirement ID '{rid}'")
            continue
        req_by_id[rid] = req
        if req.get("type") == "nfr" and not req.get("nfr_category"):
            errors.append(f"requirements.json: {rid} has type 'nfr' but is missing 'nfr_category'")

    for rid, req in sorted(req_by_id.items()):
        for dep in req.get("depends_on", []) or []:
            if dep == rid:
                errors.append(f"requirements.json: {rid} cannot list itself in depends_on")
            elif dep not in req_by_id:
                errors.append(f"requirements.json: {rid}.depends_on references unknown requirement '{dep}'")
        sup = req.get("superseded_by")
        if sup is not None:
            if sup == rid:
                errors.append(f"requirements.json: {rid} cannot supersede itself")
            elif sup not in req_by_id:
                errors.append(f"requirements.json: {rid}.superseded_by references unknown requirement '{sup}'")

    tc_by_id: dict[str, dict[str, Any]] = {}
    req_to_tcs: dict[str, list[str]] = {rid: [] for rid in req_by_id}
    req_to_active_tcs: dict[str, list[str]] = {rid: [] for rid in req_by_id}
    stale_reasons: dict[str, list[str]] = {}

    for tc in tcs_list if isinstance(tcs_list, list) else []:
        if not isinstance(tc, dict) or not isinstance(tc.get("id"), str):
            continue
        tid = tc["id"]
        if tid in tc_by_id:
            errors.append(f"test-cases.json: duplicate test case ID '{tid}'")
            continue
        tc_by_id[tid] = tc
        if tc.get("automation_status") == "quarantined" and not tc.get("quarantine_reason"):
            errors.append(f"test-cases.json: {tid} is quarantined but missing 'quarantine_reason'")

        is_active_tc = tc.get("automation_status") != "deprecated"
        tc_req_ids = tc.get("req_ids", []) if isinstance(tc.get("req_ids"), list) else []
        req_versions = tc.get("req_versions", {}) if isinstance(tc.get("req_versions"), dict) else {}

        for rid in tc_req_ids:
            if not isinstance(rid, str):
                continue
            if rid not in req_by_id:
                errors.append(f"test-cases.json: {tid} references unknown requirement '{rid}'")
                orphan_tests.append(f"{tid} -> {rid} (unknown REQ)")
                continue
            req_to_tcs[rid].append(tid)
            if is_active_tc and req_by_id[rid].get("status") == "deprecated":
                msg = f"test-cases.json: active test {tid} references deprecated requirement '{rid}'"
                orphan_tests.append(f"{tid} -> {rid} (deprecated REQ)")
                if allow_orphans:
                    warnings.append(f"ORPHAN TEST: {msg}")
                else:
                    errors.append(msg)
            if is_active_tc:
                req_to_active_tcs[rid].append(tid)
                recorded_ver = req_versions.get(rid)
                current_ver = req_by_id[rid].get("version")
                if isinstance(recorded_ver, int) and isinstance(current_ver, int) and recorded_ver < current_ver:
                    stale_reasons.setdefault(tid, []).append(f"{rid} v{recorded_ver} < v{current_ver}")
                    warnings.append(
                        f"STALE TEST: {tid} was designed for {rid} v{recorded_ver}, current version is v{current_ver}"
                    )
        if tid in stale_reasons:
            stale_tcs.append(tid)

    for rid, req in sorted(req_by_id.items()):
        if req.get("status") == "deprecated":
            continue
        if not req_to_active_tcs.get(rid):
            orphan_reqs.append(rid)
            msg = f"ORPHAN REQUIREMENT: {rid} ('{req.get('title', '')}') has no active mapped test cases"
            if allow_orphans:
                warnings.append(msg)
            else:
                errors.append(msg)

    res_dir = results_dir if results_dir is not None else quality_dir / "results"
    records, sarif_findings, perf_imported, res_errors = _ingest_all_results(res_dir)
    errors.extend(res_errors)

    tc_agg: dict[str, dict[str, Any]] = {}
    for rec in records:
        if not rec["tc_ids"]:
            label = f"{rec['source']}::{rec['raw_name']} (untagged)"
            orphan_tests.append(label)
            msg = f"ORPHAN TEST RESULT: {label} has no [TC-###] tag"
            if allow_orphans:
                warnings.append(msg)
            else:
                errors.append(msg)
            continue
        for tid in rec["tc_ids"]:
            if tid not in tc_by_id:
                label = f"{rec['source']}::{rec['raw_name']} ({tid} unknown)"
                orphan_tests.append(label)
                msg = f"ORPHAN TEST RESULT: {label} does not exist in test-cases.json"
                if allow_orphans:
                    warnings.append(msg)
                else:
                    errors.append(msg)
                continue
            expected_reqs = set(tc_by_id[tid].get("req_ids", []))
            for rid in rec["req_ids"]:
                if rid not in expected_reqs:
                    label = f"{rec['source']}::{rec['raw_name']} ({tid} tagged {rid}, expected {sorted(expected_reqs)})"
                    orphan_tests.append(label)
                    msg = f"ORPHAN TEST RESULT: {label}"
                    if allow_orphans:
                        warnings.append(msg)
                    else:
                        errors.append(msg)

            agg = tc_agg.setdefault(
                tid,
                {
                    "status": rec["status"],
                    "duration_ms": 0,
                    "runs": 0,
                    "passed": 0,
                    "failed": 0,
                    "blocked": 0,
                    "not_run": 0,
                    "messages": [],
                    "sources": set(),
                },
            )
            if STATUS_PRECEDENCE[rec["status"]] > STATUS_PRECEDENCE[agg["status"]]:
                agg["status"] = rec["status"]
            agg["duration_ms"] += rec["duration_ms"]
            agg["runs"] += 1
            agg["sources"].add(rec["source"])
            if rec["status"] == "pass":
                agg["passed"] += 1
            elif rec["status"] == "fail":
                agg["failed"] += 1
            elif rec["status"] == "blocked":
                agg["blocked"] += 1
            else:
                agg["not_run"] += 1
            if rec["message"]:
                agg["messages"].append(rec["message"])

    tc_results: dict[str, dict[str, Any]] = {}
    for tid in sorted(tc_by_id):
        if tid in tc_agg:
            e = tc_agg[tid]
            tc_results[tid] = {
                "status": e["status"],
                "duration_ms": e["duration_ms"],
                "runs": e["runs"],
                "passed": e["passed"],
                "failed": e["failed"],
                "blocked": e["blocked"],
                "not_run": e["not_run"],
                "message": " | ".join(sorted(set(e["messages"]))),
                "sources": sorted(e["sources"]),
            }
        else:
            tc_results[tid] = {
                "status": "not-run",
                "duration_ms": 0,
                "runs": 0,
                "passed": 0,
                "failed": 0,
                "blocked": 0,
                "not_run": 0,
                "message": "",
                "sources": [],
            }

    # --- Security findings (canonical JSON + SARIF dedup + secret guard) ---
    security_findings: list[dict[str, Any]] = []
    sec_keys: set[tuple[str, str, str, Any]] = set()
    sec_ids: set[str] = set()
    sec_path = quality_dir / "security-findings.json"
    if sec_path.exists():
        sdata, serr = load_json_file(sec_path)
        if serr:
            errors.append(serr)
        else:
            errors.extend(f"security-findings.json: {e}" for e in validate_json_schema(sdata, schemas["security-findings"]))
            for f in (sdata.get("findings", []) if isinstance(sdata, dict) else []):
                if not isinstance(f, dict):
                    continue
                fid = f.get("id", "")
                if fid in sec_ids:
                    errors.append(f"security-findings.json: duplicate finding ID '{fid}'")
                    continue
                sec_ids.add(fid)
                if f.get("status") in TRIAGE_REQUIRED_STATUSES and not f.get("triage_reason"):
                    errors.append(f"security-findings.json: {fid} has status '{f.get('status')}' but missing 'triage_reason'")
                for checked_col in ("title", "evidence", "remediation", "triage_reason", "rule_id"):
                    fval = str(f.get(checked_col, ""))
                    if fval and SECRET_GUARD_RE.search(fval):
                        errors.append(
                            f"security-findings.json: {fid} appears to contain an unredacted secret pattern in '{checked_col}'"
                        )
                for rid in f.get("req_ids", []) or []:
                    if rid not in req_by_id:
                        errors.append(f"security-findings.json: {fid} references unknown requirement '{rid}'")
                reg_tc = f.get("regression_tc_id")
                if reg_tc and reg_tc not in tc_by_id:
                    errors.append(f"security-findings.json: {fid} references unknown regression_tc_id '{reg_tc}'")
                security_findings.append(f)
                sec_keys.add((str(f.get("source_tool", "")), str(f.get("rule_id", "")), str(f.get("file", "")), f.get("line")))

    for sf in sarif_findings:
        key = (str(sf.get("source_tool", "")), str(sf.get("rule_id", "")), str(sf.get("file", "")), sf.get("line"))
        if key not in sec_keys:
            sec_keys.add(key)
            security_findings.append(sf)

    # --- Performance results (canonical JSON + imported k6/JTL) ---
    perf_runs: list[dict[str, Any]] = []
    perf_ids: set[str] = set()
    perf_path = quality_dir / "perf-results.json"
    if perf_path.exists():
        pdata, perr = load_json_file(perf_path)
        if perr:
            errors.append(perr)
        else:
            errors.extend(f"perf-results.json: {e}" for e in validate_json_schema(pdata, schemas["perf-results"]))
            for pr in (pdata.get("runs", []) if isinstance(pdata, dict) else []):
                if not isinstance(pr, dict):
                    continue
                pid = pr.get("id", "")
                if pid in perf_ids:
                    errors.append(f"perf-results.json: duplicate run ID '{pid}'")
                    continue
                perf_ids.add(pid)
                for rid in pr.get("req_ids", []) or []:
                    if rid not in req_by_id:
                        errors.append(f"perf-results.json: {pid} references unknown requirement '{rid}'")
                for tid in pr.get("tc_ids", []) or []:
                    if tid not in tc_by_id:
                        errors.append(f"perf-results.json: {pid} references unknown test case '{tid}'")
                perf_runs.append(pr)
    perf_runs.extend(perf_imported)

    # --- Flaky history (optional auto-detect under quality/flaky-history/) ---
    flaky_report: dict[str, Any] | None = None
    flaky_dir = quality_dir / "flaky-history"
    if flaky_dir.is_dir() and any(flaky_dir.rglob("*.xml")):
        flaky_report = analyze_flaky_history(flaky_dir, quality_dir=quality_dir)
        errors.extend(flaky_report.get("errors", []))

    # --- Requirement rollups & metrics ---
    req_rows: list[dict[str, Any]] = []
    active_reqs = covered_active_reqs = verified_active_reqs = 0
    must_active_reqs = must_covered_reqs = must_verified_reqs = 0
    unverified_must_ids: list[str] = []

    for rid in sorted(req_by_id):
        req = req_by_id[rid]
        mapped_all = sorted(set(req_to_tcs.get(rid, [])))
        mapped_active = sorted(set(req_to_active_tcs.get(rid, [])))
        non_q = [tid for tid in mapped_active if tc_by_id[tid].get("automation_status") != "quarantined"]
        pool = non_q if non_q else mapped_active

        if req.get("status") == "deprecated":
            rollup = "deprecated"
        elif not mapped_active:
            rollup = "orphan"
        else:
            sts = [tc_results[tid]["status"] for tid in pool]
            rollup = "fail" if "fail" in sts else "blocked" if "blocked" in sts else "not-run" if "not-run" in sts else "pass"

        if req.get("status") != "deprecated":
            active_reqs += 1
            if mapped_active:
                covered_active_reqs += 1
            if rollup == "pass":
                verified_active_reqs += 1
            if req.get("priority") == "Must":
                must_active_reqs += 1
                if mapped_active:
                    must_covered_reqs += 1
                if rollup == "pass":
                    must_verified_reqs += 1
                else:
                    unverified_must_ids.append(rid)

        req_rows.append(
            {
                "req": req,
                "mapped_tcs": mapped_all,
                "active_tcs": mapped_active,
                "rollup_status": rollup,
                "has_stale_tc": any(tid in stale_reasons for tid in mapped_active),
            }
        )

    active_tcs = [tid for tid in sorted(tc_by_id) if tc_by_id[tid].get("automation_status") != "deprecated"]
    quarantined_tcs = [tid for tid in active_tcs if tc_by_id[tid].get("automation_status") == "quarantined"]
    counted_tcs = [tid for tid in active_tcs if tc_by_id[tid].get("automation_status") != "quarantined"]
    passed_tcs = sum(1 for tid in counted_tcs if tc_results[tid]["status"] == "pass")
    failed_tcs = sum(1 for tid in counted_tcs if tc_results[tid]["status"] == "fail")
    blocked_tcs = sum(1 for tid in counted_tcs if tc_results[tid]["status"] == "blocked")
    not_run_tcs = sum(1 for tid in counted_tcs if tc_results[tid]["status"] == "not-run")

    def pct(num: int, den: int) -> float:
        return round((num / den) * 100.0, 1) if den > 0 else 0.0

    sec_open_crit = sum(1 for f in security_findings if f.get("status") == "open" and f.get("severity") == "critical")
    sec_open_high = sum(1 for f in security_findings if f.get("status") == "open" and f.get("severity") == "high")
    sec_open_med = sum(1 for f in security_findings if f.get("status") == "open" and f.get("severity") == "medium")
    sec_unverified_fixed = [
        f.get("id", "?")
        for f in security_findings
        if f.get("status") == "fixed"
        and f.get("severity") in {"critical", "high"}
        and (not f.get("regression_tc_id") or tc_results.get(f["regression_tc_id"], {}).get("status") != "pass")
    ]

    metrics = {
        "total_requirements": len(req_by_id),
        "active_requirements": active_reqs,
        "covered_requirements": covered_active_reqs,
        "verified_requirements": verified_active_reqs,
        "must_requirements": must_active_reqs,
        "must_covered_requirements": must_covered_reqs,
        "must_verified_requirements": must_verified_reqs,
        "unverified_must_ids": unverified_must_ids,
        "design_coverage_pct": pct(covered_active_reqs, active_reqs),
        "must_coverage_pct": pct(must_covered_reqs, must_active_reqs),
        "verified_req_pct": pct(verified_active_reqs, active_reqs),
        "total_test_cases": len(tc_by_id),
        "active_test_cases": len(active_tcs),
        "counted_test_cases": len(counted_tcs),
        "quarantined_tests": len(quarantined_tcs),
        "passed_tests": passed_tcs,
        "failed_tests": failed_tcs,
        "blocked_tests": blocked_tcs,
        "not_run_tests": not_run_tcs,
        "tc_pass_rate_pct": pct(passed_tcs, len(counted_tcs)),
        "orphan_requirements_count": len(set(orphan_reqs)),
        "orphan_tests_count": len(set(orphan_tests)),
        "stale_tests_count": len(set(stale_tcs)),
        "security_findings_total": len(security_findings),
        "security_open_critical": sec_open_crit,
        "security_open_high": sec_open_high,
        "security_open_medium": sec_open_med,
        "security_unverified_fixed": sec_unverified_fixed,
        "perf_runs_total": len(perf_runs),
        "flaky_tests_count": flaky_report["summary"]["flaky_count"] if flaky_report else 0,
        "flaky_rate_pct": flaky_report["summary"]["flaky_rate_pct"] if flaky_report else 0.0,
    }

    return {
        "ok": len(errors) == 0,
        "io_error": False,
        "project": project,
        "requirements_count": len(req_by_id),
        "test_cases_count": len(tc_by_id),
        "results_count": len(records),
        "orphan_requirements": sorted(set(orphan_reqs)),
        "orphan_tests": sorted(set(orphan_tests)),
        "stale_test_cases": sorted(set(stale_tcs)),
        "stale_reasons": stale_reasons,
        "warnings": warnings,
        "errors": errors,
        "metrics": metrics,
        "req_rows": req_rows,
        "tc_by_id": tc_by_id,
        "tc_results": tc_results,
        "security_findings": sorted(
            security_findings,
            key=lambda f: (SEVERITY_RANK.get(str(f.get("severity", "")), 9), str(f.get("id", ""))),
        ),
        "perf_runs": sorted(perf_runs, key=lambda r: str(r.get("id", ""))),
        "flaky_report": flaky_report,
    }


def _esc(value: Any) -> str:
    return html.escape(str(value), quote=True)


def render_matrix_html(analysis: dict[str, Any], generated_at: str | None = None) -> str:
    """Render deterministic, standalone, zero-CDN HTML traceability matrix."""
    m = analysis["metrics"]
    project = _esc(analysis["project"])
    subtitle_ts = f" · Generated: {_esc(generated_at)}" if generated_at else " · Deterministic snapshot"

    def badge(status: str) -> str:
        s = _esc(status)
        return f'<span class="badge status-{s}">{s}</span>'

    row_html_parts: list[str] = []
    for item in analysis["req_rows"]:
        req = item["req"]
        rid = req["id"]
        rtype = req.get("type", "")
        ncat = req.get("nfr_category", "")
        type_label = f"{rtype}/{ncat}" if ncat else rtype
        priority = req.get("priority", "")
        lifecycle = req.get("status", "")
        rollup = item["rollup_status"]
        stale_flag = "stale" if item["has_stale_tc"] else "fresh"

        tc_chips: list[str] = []
        search_terms = [rid, req.get("title", ""), req.get("description", ""), rtype, ncat, priority, lifecycle, rollup]
        for tid in item["mapped_tcs"]:
            tc = analysis["tc_by_id"][tid]
            res = analysis["tc_results"][tid]
            t_status = res["status"]
            auto_st = tc.get("automation_status", "")
            tags_suffix = ""
            if auto_st == "quarantined":
                tags_suffix += ' <span class="mini-tag tag-q">Q</span>'
            if tid in analysis["stale_reasons"]:
                tags_suffix += ' <span class="mini-tag tag-stale">STALE</span>'
            msg_html = f'<div class="tc-msg">{_esc(res["message"])}</div>' if res["message"] else ""
            tip = f"{tc.get('title', '')} | {tc.get('technique', '')} | {tc.get('level', '')}/{tc.get('test_type', '')} | {auto_st}"
            tc_chips.append(
                f'<div class="tc-chip status-border-{_esc(t_status)}" title="{_esc(tip)}">'
                f'<strong>{_esc(tid)}</strong> {badge(t_status)}{tags_suffix}'
                f'<span class="tc-meta">{_esc(tc.get("title", ""))} '
                f'<em>({_esc(tc.get("level", ""))} · {_esc(tc.get("technique", ""))} · {_esc(tc.get("risk_priority", ""))})</em></span>'
                f"{msg_html}</div>"
            )
            search_terms.extend([tid, tc.get("title", ""), tc.get("technique", ""), tc.get("level", ""), t_status, auto_st])

        tcs_cell = "".join(tc_chips) if tc_chips else '<span class="muted">No mapped test cases</span>'
        search_blob = " ".join(search_terms).lower()
        inferred_html = '<div class="mini-tag tag-inferred">inferred</div>' if req.get("inferred") else ""
        stale_badge = ' <span class="mini-tag tag-stale">STALE</span>' if item["has_stale_tc"] else ""
        row_html_parts.append(
            f'<tr data-status="{_esc(rollup)}" data-priority="{_esc(priority)}" '
            f'data-type="{_esc(rtype)}" data-stale="{stale_flag}" '
            f'data-search="{_esc(search_blob)}">'
            f'<td class="col-id"><code>{_esc(rid)}</code><div class="sub">v{_esc(req.get("version", 1))}</div>{inferred_html}</td>'
            f'<td><strong>{_esc(req.get("title", ""))}</strong><div class="sub">{_esc(req.get("description", ""))}</div></td>'
            f'<td>{_esc(type_label)}</td>'
            f'<td><span class="prio prio-{_esc(priority.lower())}">{_esc(priority)}</span></td>'
            f'<td>{_esc(lifecycle)}</td>'
            f'<td>{badge(rollup)}{stale_badge}</td>'
            f'<td class="col-tcs">{tcs_cell}</td></tr>'
        )

    orphan_reqs_html = "".join(f"<li><code>{_esc(r)}</code></li>" for r in analysis["orphan_requirements"]) or '<li class="muted">None</li>'
    orphan_tests_html = "".join(f"<li><code>{_esc(t)}</code></li>" for t in analysis["orphan_tests"]) or '<li class="muted">None</li>'
    stale_html = (
        "".join(f"<li><code>{_esc(tid)}</code> — {_esc(', '.join(analysis['stale_reasons'].get(tid, [])))}</li>" for tid in analysis["stale_test_cases"])
        or '<li class="muted">None</li>'
    )
    errors_section = ""
    if analysis["errors"]:
        err_items = "".join(f"<li>{_esc(e)}</li>" for e in analysis["errors"])
        errors_section = f'<section class="panel alert-panel"><h2>Validation Issues ({len(analysis["errors"])})</h2><ul>{err_items}</ul></section>'

    # Optional v1.1 panels
    extra_sections: list[str] = []
    if analysis["security_findings"]:
        srows = []
        for f in analysis["security_findings"]:
            loc = f"{f.get('file', '')}:{f['line']}" if f.get("line") else str(f.get("file", ""))
            reg = _esc(f.get("regression_tc_id", "—"))
            srows.append(
                f"<tr><td><code>{_esc(f.get('id', ''))}</code></td>"
                f"<td>{_esc(f.get('severity', ''))}</td>"
                f"<td>{_esc(f.get('status', ''))}</td>"
                f"<td>{_esc(f.get('source_tool', ''))}</td>"
                f"<td><code>{_esc(f.get('cwe', ''))}</code> / {_esc(f.get('owasp', ''))}</td>"
                f"<td><strong>{_esc(f.get('title', ''))}</strong><div class=\"sub\"><code>{_esc(loc)}</code> — {_esc(f.get('evidence', ''))}</div></td>"
                f"<td>{reg}</td></tr>"
            )
        extra_sections.append(
            f'<section class="panel section-gap"><h2>Security Findings ({len(analysis["security_findings"])} · Open Crit: {m["security_open_critical"]} · Open High: {m["security_open_high"]} · Open Med: {m["security_open_medium"]})</h2>'
            f'<div class="table-wrap"><table><thead><tr><th>ID</th><th>Severity</th><th>Status</th><th>Tool</th><th>CWE / OWASP</th><th>Finding &amp; Evidence</th><th>Reg. TC</th></tr></thead>'
            f'<tbody>{"".join(srows)}</tbody></table></div></section>'
        )

    if analysis["perf_runs"]:
        prows = []
        for r in analysis["perf_runs"]:
            met = r.get("metrics") or {}
            ok = _run_thresholds_passed(r)
            reg_pct = _perf_regression_pct(r)
            reg_label = f"{reg_pct:+.1f}%" if reg_pct is not None else "—"
            p_badge = badge("pass" if ok else "fail")
            prows.append(
                f"<tr><td><code>{_esc(r.get('id', ''))}</code></td>"
                f"<td>{_esc(r.get('scenario', ''))}</td>"
                f"<td>{_esc(r.get('test_type', ''))} / {_esc(r.get('tool', ''))}</td>"
                f"<td>{_esc(r.get('vus', ''))} VUs · {_esc(r.get('duration_s', ''))}s</td>"
                f"<td>{_esc(met.get('p95_ms', ''))} ms</td>"
                f"<td>{_esc(met.get('p99_ms', '—'))}</td>"
                f"<td>{_esc(met.get('error_rate_pct', ''))}%</td>"
                f"<td>{_esc(met.get('rps', ''))}</td>"
                f"<td>{_esc(reg_label)}</td>"
                f"<td>{p_badge}</td></tr>"
            )
        extra_sections.append(
            f'<section class="panel section-gap"><h2>Performance &amp; Load Summary ({len(analysis["perf_runs"])} runs)</h2>'
            f'<div class="table-wrap"><table><thead><tr><th>ID</th><th>Scenario</th><th>Type / Tool</th><th>Load</th><th>p95</th><th>p99</th><th>Error %</th><th>RPS</th><th>Baseline &Delta;</th><th>Status</th></tr></thead>'
            f'<tbody>{"".join(prows)}</tbody></table></div></section>'
        )

    if analysis["flaky_report"]:
        fr = analysis["flaky_report"]
        frows = []
        for t in fr["tests"]:
            top_sig = t["failure_clusters"][0]["signature"] if t["failure_clusters"] else "—"
            reqs_tcs = ", ".join(t["req_ids"] + t["tc_ids"]) or "—"
            frows.append(
                f"<tr><td><code>{_esc(t['test_key'])}</code></td>"
                f"<td>{_esc(reqs_tcs)}</td>"
                f"<td>{_esc(t['verdict'])}</td>"
                f"<td>{t['runs']} ({t['passed']}P/{t['failed']}F)</td>"
                f"<td>{t['flips']} ({t['flip_rate_pct']}%)</td>"
                f"<td>{_esc(top_sig)}</td></tr>"
            )
        extra_sections.append(
            f'<section class="panel section-gap"><h2>Flaky Test Detection ({fr["runs_analyzed"]} runs · {fr["summary"]["flaky_count"]} flaky · {fr["summary"]["flaky_rate_pct"]}%)</h2>'
            f'<div class="table-wrap"><table><thead><tr><th>Test Key</th><th>REQ / TC</th><th>Verdict</th><th>Runs</th><th>Flips</th><th>Top Failure Cluster</th></tr></thead>'
            f'<tbody>{"".join(frows)}</tbody></table></div></section>'
        )

    extra_kpi = ""
    if analysis["security_findings"] or analysis["perf_runs"] or analysis["flaky_report"]:
        extra_kpi = (
            f'<div class="kpi"><div class="val">{m["security_open_critical"]} / {m["security_open_high"]}</div><div class="lbl">Open Sec Crit / High</div></div>'
            f'<div class="kpi"><div class="val">{m["perf_runs_total"]}</div><div class="lbl">Perf Runs</div></div>'
            f'<div class="kpi"><div class="val">{m["flaky_tests_count"]}</div><div class="lbl">Flaky Tests</div></div>'
        )

    return f"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Traceability Matrix — {project}</title>
<style>
  :root {{
    --bg: #f6f8fa; --surface: #ffffff; --border: #d0d7de; --text: #1f2328; --muted: #656d76; --accent: #0969da;
    --pass-bg: #dafbe1; --pass-fg: #116329; --pass-bd: #1a7f37;
    --fail-bg: #ffebe9; --fail-fg: #82071e; --fail-bd: #cf222e;
    --blocked-bg: #fff8c5; --blocked-fg: #7d4e00; --blocked-bd: #bf8700;
    --notrun-bg: #eaeef2; --notrun-fg: #424a53; --notrun-bd: #8c959f;
    --orphan-bg: #fbefff; --orphan-fg: #6639ba; --orphan-bd: #8250df;
    --dep-bg: #f0f2f4; --dep-fg: #57606a; --dep-bd: #afb8c1;
  }}
  * {{ box-sizing: border-box; }}
  body {{ margin: 0; padding: 24px; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Helvetica, Arial, sans-serif; background: var(--bg); color: var(--text); line-height: 1.45; font-size: 14px; }}
  header {{ margin-bottom: 18px; }} h1 {{ margin: 0 0 4px 0; font-size: 22px; }} h2 {{ margin: 0 0 10px 0; font-size: 15px; }}
  .subtitle {{ color: var(--muted); font-size: 13px; }}
  .kpis {{ display: grid; grid-template-columns: repeat(auto-fit, minmax(135px, 1fr)); gap: 10px; margin-bottom: 16px; }}
  .kpi {{ background: var(--surface); border: 1px solid var(--border); border-radius: 8px; padding: 12px; }}
  .kpi .val {{ font-size: 20px; font-weight: 700; }} .kpi .lbl {{ font-size: 12px; color: var(--muted); }}
  .kpi.kpi-fail .val {{ color: var(--fail-fg); }} .kpi.kpi-pass .val {{ color: var(--pass-fg); }} .kpi.kpi-warn .val {{ color: var(--blocked-fg); }}
  .controls {{ background: var(--surface); border: 1px solid var(--border); border-radius: 8px; padding: 12px; margin-bottom: 16px; display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }}
  .controls input[type="search"], .controls select {{ padding: 6px 10px; border: 1px solid var(--border); border-radius: 6px; font-size: 13px; background: #fff; color: var(--text); }}
  .controls input[type="search"] {{ flex: 1 1 240px; min-width: 180px; }}
  .controls button {{ padding: 6px 10px; border: 1px solid var(--border); border-radius: 6px; background: var(--bg); color: var(--text); cursor: pointer; font-size: 13px; }}
  .match-count {{ color: var(--muted); font-size: 12px; margin-left: auto; }}
  .table-wrap {{ background: var(--surface); border: 1px solid var(--border); border-radius: 8px; overflow-x: auto; margin-bottom: 12px; }}
  table {{ width: 100%; border-collapse: collapse; min-width: 820px; }}
  th, td {{ padding: 9px 10px; border-bottom: 1px solid var(--border); vertical-align: top; text-align: left; }}
  th {{ background: #f0f3f6; font-size: 11px; text-transform: uppercase; letter-spacing: 0.03em; color: var(--muted); }}
  tr:last-child td {{ border-bottom: none; }} tr.hidden {{ display: none; }}
  .col-id {{ width: 92px; white-space: nowrap; }} .col-tcs {{ min-width: 340px; }}
  .sub {{ color: var(--muted); font-size: 12px; margin-top: 3px; overflow-wrap: anywhere; }}
  code {{ font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 12px; }}
  .badge {{ display: inline-block; padding: 2px 7px; border-radius: 999px; font-size: 11px; font-weight: 600; text-transform: uppercase; border: 1px solid transparent; }}
  .status-pass {{ background: var(--pass-bg); color: var(--pass-fg); border-color: var(--pass-bd); }}
  .status-fail {{ background: var(--fail-bg); color: var(--fail-fg); border-color: var(--fail-bd); }}
  .status-blocked {{ background: var(--blocked-bg); color: var(--blocked-fg); border-color: var(--blocked-bd); }}
  .status-not-run {{ background: var(--notrun-bg); color: var(--notrun-fg); border-color: var(--notrun-bd); }}
  .status-orphan {{ background: var(--orphan-bg); color: var(--orphan-fg); border-color: var(--orphan-bd); }}
  .status-deprecated {{ background: var(--dep-bg); color: var(--dep-fg); border-color: var(--dep-bd); }}
  .prio {{ font-weight: 600; font-size: 12px; }} .prio-must {{ color: var(--fail-fg); }} .prio-should {{ color: var(--blocked-fg); }} .prio-could {{ color: var(--accent); }} .prio-wont {{ color: var(--muted); }}
  .tc-chip {{ border-left: 3px solid var(--notrun-bd); padding: 4px 8px; margin-bottom: 5px; background: #fafbfc; border-radius: 0 4px 4px 0; font-size: 12px; }}
  .status-border-pass {{ border-left-color: var(--pass-bd); }} .status-border-fail {{ border-left-color: var(--fail-bd); }} .status-border-blocked {{ border-left-color: var(--blocked-bd); }} .status-border-not-run {{ border-left-color: var(--notrun-bd); }}
  .tc-meta {{ display: block; color: var(--text); margin-top: 2px; overflow-wrap: anywhere; }} .tc-meta em {{ color: var(--muted); font-style: normal; }}
  .tc-msg {{ color: var(--fail-fg); font-size: 11px; margin-top: 2px; font-family: ui-monospace, SFMono-Regular, Menlo, monospace; overflow-wrap: anywhere; }}
  .mini-tag {{ display: inline-block; font-size: 10px; font-weight: 700; padding: 1px 5px; border-radius: 4px; margin-left: 3px; vertical-align: middle; }}
  .tag-q {{ background: var(--blocked-bg); color: var(--blocked-fg); border: 1px solid var(--blocked-bd); }}
  .tag-stale {{ background: #ffe8cc; color: #9a3412; border: 1px solid #c2410c; }}
  .tag-inferred {{ background: #ddf4ff; color: #0550ae; border: 1px solid #54aeff; margin-left: 0; margin-top: 3px; }}
  .grid-panels {{ display: grid; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); gap: 12px; margin-bottom: 16px; }}
  .panel {{ background: var(--surface); border: 1px solid var(--border); border-radius: 8px; padding: 14px; }}
  .section-gap {{ margin-bottom: 16px; }}
  .panel ul {{ margin: 0; padding-left: 18px; }} .panel li {{ margin-bottom: 4px; overflow-wrap: anywhere; }}
  .alert-panel {{ border-color: var(--fail-bd); background: var(--fail-bg); margin-bottom: 16px; }}
  .muted {{ color: var(--muted); }} footer {{ color: var(--muted); font-size: 12px; text-align: center; margin-top: 12px; }}
  @media print {{ body {{ background: #fff; padding: 8px; font-size: 11px; }} .controls {{ display: none; }} tr.hidden {{ display: table-row !important; }} .table-wrap, .panel, .kpi {{ border-color: #999; break-inside: avoid; }} table {{ min-width: 0; }} }}
</style>
</head>
<body>
<header>
  <h1>Traceability Matrix — {project}</h1>
  <div class="subtitle">Requirement &harr; Test Case &harr; Execution Result &harr; Security / Perf / Flaky{subtitle_ts}</div>
</header>

<section class="kpis" aria-label="Summary metrics">
  <div class="kpi"><div class="val">{m["active_requirements"]}</div><div class="lbl">Active REQs ({m["total_requirements"]} total)</div></div>
  <div class="kpi"><div class="val">{m["design_coverage_pct"]}%</div><div class="lbl">Design Coverage</div></div>
  <div class="kpi"><div class="val">{m["must_coverage_pct"]}%</div><div class="lbl">Must Coverage</div></div>
  <div class="kpi"><div class="val">{m["verified_req_pct"]}%</div><div class="lbl">Verified REQs</div></div>
  <div class="kpi"><div class="val">{m["tc_pass_rate_pct"]}%</div><div class="lbl">TC Pass Rate</div></div>
  <div class="kpi kpi-pass"><div class="val">{m["passed_tests"]}</div><div class="lbl">Passed TCs</div></div>
  <div class="kpi kpi-fail"><div class="val">{m["failed_tests"]}</div><div class="lbl">Failed TCs</div></div>
  <div class="kpi kpi-warn"><div class="val">{m["blocked_tests"]}</div><div class="lbl">Blocked TCs</div></div>
  <div class="kpi"><div class="val">{m["not_run_tests"]}</div><div class="lbl">Not-Run TCs</div></div>
  <div class="kpi"><div class="val">{m["orphan_requirements_count"]} / {m["orphan_tests_count"]}</div><div class="lbl">Orphan REQs / Tests</div></div>
  {extra_kpi}
</section>

{errors_section}

<div class="controls" role="region" aria-label="Matrix filters">
  <input id="q" type="search" placeholder="Search REQ, TC, title, technique, level..." aria-label="Search matrix">
  <select id="fStatus" aria-label="Filter by status"><option value="">All statuses</option><option value="pass">pass</option><option value="fail">fail</option><option value="blocked">blocked</option><option value="not-run">not-run</option><option value="orphan">orphan</option><option value="deprecated">deprecated</option></select>
  <select id="fPriority" aria-label="Filter by priority"><option value="">All priorities</option><option value="Must">Must</option><option value="Should">Should</option><option value="Could">Could</option><option value="Wont">Wont</option></select>
  <select id="fType" aria-label="Filter by type"><option value="">All types</option><option value="functional">functional</option><option value="nfr">nfr</option></select>
  <button id="fReset" type="button">Reset</button>
  <span class="match-count" id="matchCount"></span>
</div>

<div class="table-wrap">
  <table id="matrix">
    <thead><tr><th>ID</th><th>Requirement</th><th>Type</th><th>Priority</th><th>Lifecycle</th><th>Rollup</th><th>Mapped Test Cases &amp; Latest Result</th></tr></thead>
    <tbody>{"".join(row_html_parts)}</tbody>
  </table>
</div>

<section class="grid-panels">
  <div class="panel"><h2>Orphan Requirements ({m["orphan_requirements_count"]})</h2><ul>{orphan_reqs_html}</ul></div>
  <div class="panel"><h2>Orphan Tests &amp; Results ({m["orphan_tests_count"]})</h2><ul>{orphan_tests_html}</ul></div>
  <div class="panel"><h2>Stale Test Cases ({m["stale_tests_count"]})</h2><ul>{stale_html}</ul></div>
</section>

{"".join(extra_sections)}

<footer>Standalone offline report generated by Quality-app-skill (zero external assets). Quarantined TCs: {m["quarantined_tests"]}.</footer>

<script>
(function () {{
  var q = document.getElementById("q"), fStatus = document.getElementById("fStatus"), fPriority = document.getElementById("fPriority"), fType = document.getElementById("fType"), fReset = document.getElementById("fReset"), matchCount = document.getElementById("matchCount");
  var rows = Array.prototype.slice.call(document.querySelectorAll("#matrix tbody tr"));
  function apply() {{
    var needle = q.value.trim().toLowerCase(), st = fStatus.value, pr = fPriority.value, ty = fType.value, shown = 0;
    rows.forEach(function (r) {{
      var ok = (!needle || r.getAttribute("data-search").indexOf(needle) !== -1) && (!st || r.getAttribute("data-status") === st) && (!pr || r.getAttribute("data-priority") === pr) && (!ty || r.getAttribute("data-type") === ty);
      r.classList.toggle("hidden", !ok); if (ok) shown += 1;
    }});
    matchCount.textContent = shown + " / " + rows.length + " rows";
  }}
  q.addEventListener("input", apply); fStatus.addEventListener("change", apply); fPriority.addEventListener("change", apply); fType.addEventListener("change", apply);
  fReset.addEventListener("click", function () {{ q.value = ""; fStatus.value = ""; fPriority.value = ""; fType.value = ""; apply(); }});
  apply();
}})();
</script>
</body>
</html>
"""


def evaluate_gates(analysis: dict[str, Any], gates_cfg: dict[str, Any]) -> list[dict[str, Any]]:
    """Evaluate every configured quality-gate threshold without short-circuiting."""
    m = analysis["metrics"]
    checks: list[dict[str, Any]] = []

    def add_check(name: str, passed: bool, actual: Any, expected: str) -> None:
        checks.append({"gate": name, "passed": passed, "actual": actual, "expected": expected})

    if "min_requirement_coverage_pct" in gates_cfg:
        thr = gates_cfg["min_requirement_coverage_pct"]
        add_check("min_requirement_coverage_pct", m["design_coverage_pct"] >= thr, m["design_coverage_pct"], f">= {thr}%")
    if "min_must_coverage_pct" in gates_cfg:
        thr = gates_cfg["min_must_coverage_pct"]
        add_check("min_must_coverage_pct", m["must_coverage_pct"] >= thr, m["must_coverage_pct"], f">= {thr}%")
    if "min_pass_rate_pct" in gates_cfg:
        thr = gates_cfg["min_pass_rate_pct"]
        add_check("min_pass_rate_pct", m["tc_pass_rate_pct"] >= thr, m["tc_pass_rate_pct"], f">= {thr}%")
    if "max_failed_tests" in gates_cfg:
        thr = gates_cfg["max_failed_tests"]
        add_check("max_failed_tests", m["failed_tests"] <= thr, m["failed_tests"], f"<= {thr}")
    if "max_blocked_tests" in gates_cfg:
        thr = gates_cfg["max_blocked_tests"]
        add_check("max_blocked_tests", m["blocked_tests"] <= thr, m["blocked_tests"], f"<= {thr}")
    if "max_orphan_requirements" in gates_cfg:
        thr = gates_cfg["max_orphan_requirements"]
        add_check("max_orphan_requirements", m["orphan_requirements_count"] <= thr, m["orphan_requirements_count"], f"<= {thr}")
    if "max_orphan_tests" in gates_cfg:
        thr = gates_cfg["max_orphan_tests"]
        add_check("max_orphan_tests", m["orphan_tests_count"] <= thr, m["orphan_tests_count"], f"<= {thr}")
    if "max_quarantined_tests" in gates_cfg:
        thr = gates_cfg["max_quarantined_tests"]
        add_check("max_quarantined_tests", m["quarantined_tests"] <= thr, m["quarantined_tests"], f"<= {thr}")
    if gates_cfg.get("fail_on_stale_tests"):
        add_check("fail_on_stale_tests", m["stale_tests_count"] == 0, m["stale_tests_count"], "== 0")
    if gates_cfg.get("require_all_must_verified"):
        unv = m["unverified_must_ids"]
        add_check("require_all_must_verified", len(unv) == 0, unv, "all active Must REQs pass")

    # v1.1 Security gates (default to 0 open Critical/High whenever security findings exist, or when explicitly set)
    if analysis["security_findings"] or "max_new_critical_security" in gates_cfg:
        thr = gates_cfg.get("max_new_critical_security", 0)
        add_check("max_new_critical_security", m["security_open_critical"] <= thr, m["security_open_critical"], f"<= {thr}")
    if analysis["security_findings"] or "max_new_high_security" in gates_cfg:
        thr = gates_cfg.get("max_new_high_security", 0)
        add_check("max_new_high_security", m["security_open_high"] <= thr, m["security_open_high"], f"<= {thr}")
    if "max_open_medium_security" in gates_cfg:
        thr = gates_cfg["max_open_medium_security"]
        add_check("max_open_medium_security", m["security_open_medium"] <= thr, m["security_open_medium"], f"<= {thr}")
    if gates_cfg.get("require_regression_tc_for_fixed_security"):
        unv_fix = m["security_unverified_fixed"]
        add_check("require_regression_tc_for_fixed_security", len(unv_fix) == 0, unv_fix, "all fixed Crit/High have passing regression TC")

    # v1.1 Performance gates
    if analysis["perf_runs"]:
        runs = analysis["perf_runs"]
        if gates_cfg.get("fail_on_perf_threshold_breach", True):
            breached = [r.get("id", "?") for r in runs if not _run_thresholds_passed(r)]
            add_check("fail_on_perf_threshold_breach", len(breached) == 0, breached, "all perf runs pass inline thresholds")
        if "max_perf_p95_ms" in gates_cfg:
            thr = gates_cfg["max_perf_p95_ms"]
            worst = max((r.get("metrics") or {}).get("p95_ms", 0) for r in runs)
            add_check("max_perf_p95_ms", worst <= thr, worst, f"<= {thr} ms")
        if "max_perf_p99_ms" in gates_cfg:
            thr = gates_cfg["max_perf_p99_ms"]
            vals = [(r.get("metrics") or {}).get("p99_ms") for r in runs if (r.get("metrics") or {}).get("p99_ms") is not None]
            if vals:
                add_check("max_perf_p99_ms", max(vals) <= thr, max(vals), f"<= {thr} ms")
        if "max_perf_error_rate_pct" in gates_cfg:
            thr = gates_cfg["max_perf_error_rate_pct"]
            worst = max((r.get("metrics") or {}).get("error_rate_pct", 0) for r in runs)
            add_check("max_perf_error_rate_pct", worst <= thr, worst, f"<= {thr}%")
        if "min_perf_rps" in gates_cfg:
            thr = gates_cfg["min_perf_rps"]
            worst = min((r.get("metrics") or {}).get("rps", 0) for r in runs)
            add_check("min_perf_rps", worst >= thr, worst, f">= {thr} rps")
        if "max_perf_latency_regression_pct" in gates_cfg:
            thr = gates_cfg["max_perf_latency_regression_pct"]
            regs = [x for x in (_perf_regression_pct(r) for r in runs) if x is not None]
            if regs:
                add_check("max_perf_latency_regression_pct", max(regs) <= thr, max(regs), f"<= {thr}%")

    # v1.1 Flaky gates
    if analysis["flaky_report"]:
        if "max_flaky_tests" in gates_cfg:
            thr = gates_cfg["max_flaky_tests"]
            add_check("max_flaky_tests", m["flaky_tests_count"] <= thr, m["flaky_tests_count"], f"<= {thr}")
        if "max_flaky_rate_pct" in gates_cfg:
            thr = gates_cfg["max_flaky_rate_pct"]
            add_check("max_flaky_rate_pct", m["flaky_rate_pct"] <= thr, m["flaky_rate_pct"], f"<= {thr}%")

    return checks


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="quality.py",
        description="Zero-dependency QA traceability, security, performance, flaky-test, and gate CLI.",
        epilog="Exit codes: 0=pass, 1=validation/secret-guard error, 2=gate failure, 3=CLI/IO error.",
    )
    sub = parser.add_subparsers(dest="command", required=True)

    p_val = sub.add_parser("validate", help="Validate schemas, IDs, integrity, orphans, security, and perf results.")
    p_val.add_argument("quality_dir", type=Path, help="Path to quality/ directory.")
    p_val.add_argument("--results", type=Path, default=None, help="Override results directory.")
    p_val.add_argument("--allow-orphans", action="store_true", help="Downgrade orphan errors to warnings.")
    p_val.add_argument("--format", choices=("text", "json"), default="text", help="Output format.")

    p_mat = sub.add_parser("matrix", help="Generate standalone zero-CDN HTML traceability matrix.")
    p_mat.add_argument("quality_dir", type=Path, help="Path to quality/ directory.")
    p_mat.add_argument("--results", type=Path, default=None, help="Override results directory.")
    p_mat.add_argument("--out", type=Path, default=None, help="Output HTML path.")
    p_mat.add_argument("--generated-at", default=None, help="Optional ISO-8601 timestamp (omit for determinism).")

    p_gate = sub.add_parser("gates", help="Enforce quality-gates.json thresholds.")
    p_gate.add_argument("quality_dir", type=Path, help="Path to quality/ directory.")
    p_gate.add_argument("--results", type=Path, default=None, help="Override results directory.")
    p_gate.add_argument("--gates", type=Path, default=None, help="Override quality-gates.json path.")
    p_gate.add_argument("--format", choices=("text", "json"), default="text", help="Output format.")

    p_flaky = sub.add_parser("flaky", help="Detect and rank flaky tests across repeated JUnit XML runs.")
    p_flaky.add_argument("history_dir", type=Path, help="Directory containing repeated JUnit XML run files.")
    p_flaky.add_argument("--quality-dir", type=Path, default=None, help="Optional quality/ dir for REQ/TC enrichment.")
    p_flaky.add_argument("--out", type=Path, default=None, help="Optional JSON output file path.")
    p_flaky.add_argument("--format", choices=("text", "json"), default="text", help="Output format.")
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    try:
        args = parser.parse_args(argv)
    except SystemExit as exc:
        return EXIT_OK if exc.code == 0 else EXIT_IO_ERROR

    if args.command == "validate":
        report = _load_and_analyze(args.quality_dir, results_dir=args.results, allow_orphans=args.allow_orphans)
        if args.format == "json":
            public = {k: report[k] for k in ("ok", "requirements_count", "test_cases_count", "results_count", "orphan_requirements", "orphan_tests", "stale_test_cases", "warnings", "errors", "metrics") if k in report}
            print(json.dumps(public, indent=2, sort_keys=True))
        else:
            status = "PASS" if report["ok"] else "FAIL"
            print(f"[{status}] validate {args.quality_dir}")
            print(
                f"  requirements={report.get('requirements_count', 0)} test_cases={report.get('test_cases_count', 0)} "
                f"results={report.get('results_count', 0)} orphan_reqs={len(report['orphan_requirements'])} "
                f"orphan_tests={len(report['orphan_tests'])} stale_tcs={len(report['stale_test_cases'])} "
                f"sec_findings={report['metrics'].get('security_findings_total', 0)} "
                f"perf_runs={report['metrics'].get('perf_runs_total', 0)}"
            )
            for w in report["warnings"]:
                print(f"  WARN: {w}")
            for e in report["errors"]:
                print(f"  ERROR: {e}")
        return EXIT_IO_ERROR if report.get("io_error") else (EXIT_OK if report["ok"] else EXIT_VALIDATION_ERROR)

    if args.command == "matrix":
        analysis = _load_and_analyze(args.quality_dir, results_dir=args.results, allow_orphans=True)
        if analysis.get("io_error"):
            for e in analysis["errors"]:
                print(f"ERROR: {e}", file=sys.stderr)
            return EXIT_IO_ERROR
        out_path = args.out if args.out is not None else args.quality_dir / "traceability-matrix.html"
        html_doc = render_matrix_html(analysis, generated_at=args.generated_at)
        try:
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_text(html_doc, encoding="utf-8")
        except OSError as exc:
            print(f"ERROR: unable to write {out_path} ({exc})", file=sys.stderr)
            return EXIT_IO_ERROR
        m = analysis["metrics"]
        print(
            f"[OK] wrote {out_path} (active_reqs={m['active_requirements']}, coverage={m['design_coverage_pct']}%, "
            f"pass={m['passed_tests']}, fail={m['failed_tests']}, blocked={m['blocked_tests']}, not_run={m['not_run_tests']}, "
            f"orphan_reqs={m['orphan_requirements_count']}, orphan_tests={m['orphan_tests_count']}, stale={m['stale_tests_count']}, "
            f"sec={m['security_findings_total']}, perf={m['perf_runs_total']}, flaky={m['flaky_tests_count']})"
        )
        return EXIT_OK

    if args.command == "gates":
        analysis = _load_and_analyze(args.quality_dir, results_dir=args.results, allow_orphans=False)
        if analysis.get("io_error"):
            for e in analysis["errors"]:
                print(f"ERROR: {e}", file=sys.stderr)
            return EXIT_IO_ERROR
        gates_path = args.gates if args.gates is not None else args.quality_dir / "quality-gates.json"
        if gates_path.exists():
            gates_cfg, gerr = load_json_file(gates_path)
            if gerr:
                print(f"ERROR: {gerr}", file=sys.stderr)
                return EXIT_VALIDATION_ERROR
            gschema, serr = load_json_file(resolve_schemas_dir() / "quality-gates.schema.json")
            if serr:
                print(f"ERROR: {serr}", file=sys.stderr)
                return EXIT_IO_ERROR
            schema_errs = validate_json_schema(gates_cfg, gschema)
            if schema_errs:
                for e in schema_errs:
                    print(f"ERROR: {gates_path}: {e}", file=sys.stderr)
                return EXIT_VALIDATION_ERROR
        else:
            gates_cfg = dict(DEFAULT_GATES)

        if not analysis["ok"]:
            if args.format == "json":
                print(json.dumps({"ok": False, "validation_errors": analysis["errors"], "checks": []}, indent=2, sort_keys=True))
            else:
                print(f"[FAIL] gates {args.quality_dir} (validation failed before threshold evaluation)")
                for e in analysis["errors"]:
                    print(f"  ERROR: {e}")
            return EXIT_VALIDATION_ERROR

        checks = evaluate_gates(analysis, gates_cfg)
        all_passed = all(c["passed"] for c in checks)
        if args.format == "json":
            print(json.dumps({"ok": all_passed, "metrics": analysis["metrics"], "checks": checks}, indent=2, sort_keys=True))
        else:
            print(f"[{'PASS' if all_passed else 'FAIL'}] gates {args.quality_dir}")
            for c in checks:
                print(f"  [{'PASS' if c['passed'] else 'FAIL'}] {c['gate']}: actual={c['actual']} (expected {c['expected']})")
        return EXIT_OK if all_passed else EXIT_GATE_FAILURE

    if args.command == "flaky":
        report = analyze_flaky_history(args.history_dir, quality_dir=args.quality_dir)
        if report.get("io_error"):
            for e in report["errors"]:
                print(f"ERROR: {e}", file=sys.stderr)
            return EXIT_IO_ERROR
        payload = {k: report[k] for k in ("schema_version", "runs_analyzed", "summary", "tests")}
        if args.out is not None:
            try:
                args.out.parent.mkdir(parents=True, exist_ok=True)
                args.out.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
            except OSError as exc:
                print(f"ERROR: unable to write {args.out} ({exc})", file=sys.stderr)
                return EXIT_IO_ERROR
        if args.format == "json":
            print(json.dumps(payload, indent=2, sort_keys=True))
        else:
            s = report["summary"]
            print(f"[OK] flaky {args.history_dir} (runs={report['runs_analyzed']}, total={s['total_tests']}, flaky={s['flaky_count']}, stable_pass={s['stable_pass_count']}, stable_fail={s['stable_fail_count']}, flaky_rate={s['flaky_rate_pct']}%)")
            for t in report["tests"]:
                sig = t["failure_clusters"][0]["signature"] if t["failure_clusters"] else ""
                print(f"  [{t['verdict']}] {t['test_key']} runs={t['runs']} ({t['passed']}P/{t['failed']}F) flips={t['flips']} ({t['flip_rate_pct']}%) {sig}".rstrip())
        return EXIT_OK if report["ok"] else EXIT_VALIDATION_ERROR

    return EXIT_IO_ERROR


if __name__ == "__main__":
    raise SystemExit(main())
