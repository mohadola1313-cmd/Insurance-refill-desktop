package com.insurancerefill.android.data

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class BranchSessionCoordinatorClientTest {
    @Test
    fun acceptsOnlyAppsScriptApiExecutableDeploymentIds() {
        assertTrue(BranchSessionCoordinatorClient("AKfycbxExampleDeploymentId_1234567890").isConfigured())
        assertFalse(BranchSessionCoordinatorClient("").isConfigured())
        assertFalse(BranchSessionCoordinatorClient("https://script.google.com/macros/s/DEPLOYMENT_ID/exec").isConfigured())
        assertFalse(BranchSessionCoordinatorClient("short").isConfigured())
    }
}
