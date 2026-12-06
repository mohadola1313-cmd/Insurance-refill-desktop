package com.insurancerefill.android

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.insurancerefill.android.data.BranchCloudSession
import com.insurancerefill.android.data.BranchCloudSessionManager

/**
 * Process-local holder for the one active cloud branch session. It intentionally
 * does not persist OAuth tokens, leases or fencing tokens across process death.
 */
object BranchCloudSessionRegistry {
    var activeSession by mutableStateOf<BranchCloudSession?>(null)
        private set
    var manager by mutableStateOf<BranchCloudSessionManager?>(null)
        private set
    var leaseHealthy by mutableStateOf(true)
        private set
    var lastActivityAtMillis by mutableStateOf(System.currentTimeMillis())
        private set

    fun activate(sessionManager: BranchCloudSessionManager, session: BranchCloudSession) {
        require(session.readyForWork) { "A branch session cannot be activated before snapshot validation and recovery." }
        manager = sessionManager
        activeSession = session
        leaseHealthy = true
        touch()
    }

    fun update(session: BranchCloudSession) {
        check(manager != null) { "No cloud session manager is registered." }
        activeSession = session
        leaseHealthy = true
        touch()
    }

    fun setLeaseHealth(healthy: Boolean) {
        leaseHealthy = healthy
    }

    fun touch() {
        lastActivityAtMillis = System.currentTimeMillis()
    }

    fun clear() {
        activeSession = null
        manager = null
        leaseHealthy = true
        touch()
    }
}
