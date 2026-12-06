package com.insurancerefill.android.data

import org.junit.Assert.assertEquals
import org.junit.Test
import java.math.BigDecimal
import java.time.LocalDate

class RefillRulesParityTest {
    @Test
    fun purchaseAndInvoiceKeysMatchDesktopIdentityRules() {
        assertEquals(
            "MEM-01|2026-12-01 10:30:00|P0661|ITEM-A",
            RefillRules.purchaseLineKey("MEM-01", "2026-12-01 10:30:00", "p0661", "item-a")
        )
        assertEquals(
            "MEM-01|2026-12-01 10:30:00|P0661",
            RefillRules.invoiceKey("MEM-01", "2026-12-01 10:30:00", "p0661")
        )
    }

    @Test
    fun milkDueDateUsesInvoiceMilkTotalAndAwayFromZeroRounding() {
        val date = LocalDate.parse("2026-12-01")
        assertEquals(date.plusDays(4), RefillRules.dueDate(date, true, BigDecimal("1.25"), BigDecimal.ZERO))
        assertEquals(date.plusDays(11), RefillRules.dueDate(date, true, BigDecimal("4"), BigDecimal.ZERO))
        assertEquals(date.plusDays(28), RefillRules.dueDate(date, true, BigDecimal("10"), BigDecimal.ZERO))
    }

    @Test
    fun nonMilkDueDateUsesExactAverageQuantityBoundaries() {
        val date = LocalDate.parse("2026-12-01")
        assertEquals(date.plusDays(28), RefillRules.dueDate(date, false, BigDecimal.ZERO, BigDecimal("1.5")))
        assertEquals(date.plusDays(56), RefillRules.dueDate(date, false, BigDecimal.ZERO, BigDecimal("1.5001")))
        assertEquals(date.plusDays(56), RefillRules.dueDate(date, false, BigDecimal.ZERO, BigDecimal("2.5")))
        assertEquals(date.plusDays(84), RefillRules.dueDate(date, false, BigDecimal.ZERO, BigDecimal("2.5001")))
    }
}
