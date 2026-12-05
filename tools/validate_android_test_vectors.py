#!/usr/bin/env python3
"""Validate the shared Desktop/Android business-rule fixtures without Android emulator startup."""
from datetime import date, datetime, timedelta
from decimal import Decimal, ROUND_HALF_UP
import json
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
VECTORS = json.loads((ROOT / "docs" / "ANDROID_CROSS_PLATFORM_TEST_VECTORS.json").read_text(encoding="utf-8"))


def line_key(member, full_time, branch, item):
    return "|".join((member.strip(), full_time.strip(), branch.strip().upper(), item.strip().upper()))


def invoice_key(member, full_time, branch):
    return "|".join((member.strip(), full_time.strip(), branch.strip().upper()))


def due_date(case):
    transaction = date.fromisoformat(case["transactionDate"])
    if case["isMilk"]:
        quantity = Decimal(str(case["milkInvoiceTotalQuantity"]))
        days = 28 if quantity >= 10 else int((quantity * Decimal("2.8")).quantize(Decimal("1"), rounding=ROUND_HALF_UP))
    else:
        average = Decimal(str(case["nonMilkAverageQuantity"]))
        days = 28 if average <= Decimal("1.5") else 56 if average <= Decimal("2.5") else 84
    return days, (transaction + timedelta(days=days)).isoformat()


def effective_status(case):
    return case.get("lineModifiedStatus") or case.get("invoiceModifiedStatus") or case["autoStatus"]


def effective_due_date(case):
    return case.get("lineModifiedDueDate") or case.get("invoiceModifiedDueDate") or case["calculatedDueDate"]


def is_automatically_complete(old, newer):
    return (
        old["membershipId"] == newer["membershipId"]
        and old["branch"].casefold() == newer["branch"].casefold()
        and old["itemCode"].casefold() == newer["itemCode"].casefold()
        and datetime.fromisoformat(newer["fullTrxTime"]) > datetime.fromisoformat(old["fullTrxTime"])
    )


class SharedContractVectors(unittest.TestCase):
    def test_contract_version_and_baseline(self):
        self.assertEqual("1.0.0", VECTORS["contractVersion"])
        self.assertEqual("2.0.7", VECTORS["reference"]["desktopVersion"])
        self.assertEqual(40, len(VECTORS["reference"]["desktopCommit"]))

    def test_purchase_line_keys(self):
        for case in VECTORS["purchaseLineKeys"]:
            with self.subTest(case=case["id"]):
                self.assertEqual(case["expected"], line_key(case["membershipId"], case["fullTrxTime"], case["branch"], case["itemCode"]))

    def test_invoice_keys(self):
        for case in VECTORS["invoiceKeys"]:
            with self.subTest(case=case["id"]):
                self.assertEqual(case["expected"], invoice_key(case["membershipId"], case["fullTrxTime"], case["branch"]))

    def test_due_date_boundaries(self):
        for case in VECTORS["dueDates"]:
            with self.subTest(case=case["id"]):
                self.assertEqual((case["expectedDays"], case["expectedDueDate"]), due_date(case))

    def test_duplicate_merge(self):
        fixture = VECTORS["duplicateMerge"]
        rows = fixture["input"]
        self.assertEqual(1, len({line_key(x["membershipId"], x["fullTrxTime"], x["branch"], x["itemCode"]) for x in rows}))
        self.assertEqual(fixture["expected"]["quantity"], sum(x["quantity"] for x in rows))
        self.assertEqual(fixture["expected"]["preNetValue"], sum(x["preNetValue"] for x in rows))

    def test_invoice_aggregation(self):
        fixture = VECTORS["invoiceAggregation"]
        lines = fixture["lines"]
        total_quantity = sum(x["quantity"] for x in lines)
        total_value = sum(x["preNetValue"] for x in lines)
        self.assertEqual(fixture["expected"]["totalQuantity"], total_quantity)
        self.assertEqual(fixture["expected"]["lineCount"], len(lines))
        self.assertEqual(Decimal(str(fixture["expected"]["averageQuantity"])), Decimal(total_quantity) / Decimal(len(lines)))
        self.assertEqual(fixture["expected"]["netValueSum"], total_value)

    def test_automatic_completion(self):
        for case in VECTORS["automaticCompletion"]["cases"]:
            with self.subTest(case=case["id"]):
                actual = "Complete" if is_automatically_complete(case["old"], case["newer"]) else "Unchanged"
                self.assertEqual(case["expectedOldStatus"], actual)

    def test_effective_status_precedence(self):
        for case in VECTORS["effectiveStatus"]:
            with self.subTest(case=case["id"]):
                self.assertEqual(case["expected"], effective_status(case))

    def test_effective_due_date_precedence(self):
        for case in VECTORS["effectiveDueDate"]:
            with self.subTest(case=case["id"]):
                self.assertEqual(case["expected"], effective_due_date(case))

    def test_follow_up_contract(self):
        follow_up = VECTORS["followUp"]
        self.assertEqual(5, len(follow_up["actions"]))
        self.assertEqual(1000, follow_up["maxNotesLength"])
        self.assertIn("Action and Notes remain", follow_up["resetRule"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
