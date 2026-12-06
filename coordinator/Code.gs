/**
 * Insurance Refill branch session coordinator.
 *
 * Deploy as an Apps Script API Executable. Android calls coordinatorApi through the official scripts.run endpoint.
 * Required Script Properties:
 *   BRANCH_ACCESS_JSON       {"P0661":["branch.user@example.com"]}
 *   BRANCH_FOLDER_IDS_JSON   {"P0661":"google-drive-folder-id"}
 *   ADMIN_EMAILS_JSON        ["admin@example.com"]
 *
 * Drive stores immutable snapshot objects. Script Properties hold the atomic
 * committed pointer. This avoids a last-writer-wins "latest.db" file race.
 */
const COORDINATOR_VERSION = "1.0.0";
const LEASE_SECONDS = 90;
const MAX_SNAPSHOT_BYTES = 10 * 1024 * 1024;
const BRANCH_RE = /^[A-Za-z0-9_-]{1,32}$/;

/**
 * Apps Script API Executable entry point. scripts.run accepts and returns
 * JSON-compatible objects; Android calls this function directly.
 */
function coordinatorApi(request) {
  return handleCoordinatorRequest_(request || {});
}

/** Optional browser/manual diagnostic entry point; Android does not call doPost. */
function doPost(e) {
  let request = {};
  try {
    request = e && e.postData && e.postData.contents ? JSON.parse(e.postData.contents) : {};
  } catch (err) {
    return json_({ ok: false, code: "INVALID_JSON", message: "Request body must be valid JSON." });
  }
  return json_(handleCoordinatorRequest_(request));
}

function handleCoordinatorRequest_(body) {
  try {
    const email = String(Session.getActiveUser().getEmail() || "").trim().toLowerCase();
    if (!email) return { ok: false, code: "IDENTITY_UNAVAILABLE", message: "Google account identity is unavailable for this API execution." };
    const action = String(body.action || "");
    if (action === "requestAccess") {
      const lock = LockService.getScriptLock();
      if (!lock.tryLock(25000)) return { ok: false, code: "COORDINATOR_BUSY", retryable: true };
      try { return { ok: true, result: requestAccess_(body, email), serverTime: Date.now(), coordinatorVersion: COORDINATOR_VERSION }; }
      finally { lock.releaseLock(); }
    }
    if (action === "adminListAccessRequests" || action === "adminApproveAccessRequest" || action === "adminRejectAccessRequest") {
      if (!isAdmin_(email)) return { ok: false, code: "ADMIN_REQUIRED" };
      const lock = LockService.getScriptLock();
      if (!lock.tryLock(25000)) return { ok: false, code: "COORDINATOR_BUSY", retryable: true };
      try {
        let result;
        if (action === "adminListAccessRequests") result = { requests: readAccessRequests_() };
        else if (action === "adminApproveAccessRequest") result = approveAccessRequest_(body, email);
        else result = rejectAccessRequest_(body, email);
        return { ok: true, result: result, serverTime: Date.now(), coordinatorVersion: COORDINATOR_VERSION };
      } finally { lock.releaseLock(); }
    }
    const branch = normalizeBranch_(body.branch);
    if (action === "signIn") {
      if (!isAuthorized_(branch, email)) return { ok: false, code: "BRANCH_ACCESS_DENIED", message: "This Google account is not approved for the requested branch." };
      const userId = normalizeUserId_(body.userId);
      const users = readBranchUsers_();
      const mappedEmail = users[branch] && users[branch][userId] ? String(users[branch][userId]).toLowerCase() : "";
      if (!isAdmin_(email) && mappedEmail !== email)
        return { ok: false, code: "USER_ID_NOT_APPROVED", message: "The user ID is not approved for this Google account and branch." };
      return { ok: true, result: { branch: branch, userId: userId, email: email, isAdmin: isAdmin_(email), driveFolderId: folderIdForBranch_(branch) }, serverTime: Date.now(), coordinatorVersion: COORDINATOR_VERSION };
    }
    if (!isAuthorized_(branch, email)) return { ok: false, code: "BRANCH_ACCESS_DENIED" };
    if (action === "state") return { ok: true, state: publicState_(readState_(branch)), driveFolderId: folderIdForBranch_(branch), serverTime: Date.now(), coordinatorVersion: COORDINATOR_VERSION };
    const lock = LockService.getScriptLock();
    if (!lock.tryLock(25000)) return { ok: false, code: "COORDINATOR_BUSY", retryable: true };
    try {
      const state = readState_(branch);
      const result = dispatchLocked_(action, body, branch, email, state);
      writeState_(branch, state);
      return { ok: true, result: result, serverTime: Date.now(), coordinatorVersion: COORDINATOR_VERSION };
    } finally {
      lock.releaseLock();
    }
  } catch (err) {
    return { ok: false, code: String(err && err.code || "INVALID_REQUEST"), message: String(err && err.message || err) };
  }
}

function dispatchLocked_(action, body, branch, email, state) {
  const now = Date.now();
  if (action === "acquire") {
    const sessionId = requiredText_(body.sessionId, "sessionId", 128);
    const deviceId = requiredText_(body.deviceId, "deviceId", 128);
    if (state.lease && state.lease.expiresAt > now) {
      if (state.lease.sessionId !== sessionId || state.lease.deviceId !== deviceId || state.lease.ownerEmail !== email)
        throw codedError_("BRANCH_IN_USE", "Another active session owns this branch.");
      state.lease.expiresAt = now + LEASE_SECONDS * 1000;
      state.lease.heartbeatAt = now;
      return leaseResult_(state);
    }
    if (state.lease && state.lease.dirty) {
      state.recovery = {
        required: true,
        previousSessionId: state.lease.sessionId,
        previousDeviceId: state.lease.deviceId,
        previousOwnerEmail: state.lease.ownerEmail,
        previousFencingToken: state.lease.fencingToken,
        expiredAt: now,
        lastLocalHash: state.lease.lastLocalHash || ""
      };
    }
    const props = PropertiesService.getScriptProperties();
    const fenceKey = "BRANCH_FENCE_" + branch;
    const nextFence = Number(props.getProperty(fenceKey) || "0") + 1;
    if (!Number.isSafeInteger(nextFence) || nextFence <= 0) throw new Error("Fencing counter is invalid.");
    props.setProperty(fenceKey, String(nextFence));
    state.lease = {
      branch: branch, sessionId: sessionId, deviceId: deviceId,
      ownerEmail: email, fencingToken: nextFence,
      acquiredAt: now, heartbeatAt: now, expiresAt: now + LEASE_SECONDS * 1000,
      dirty: false, lastLocalHash: ""
    };
    return leaseResult_(state);
  }
  if (action === "heartbeat") {
    const lease = requireLease_(body, state, email, now);
    lease.heartbeatAt = now;
    lease.expiresAt = now + LEASE_SECONDS * 1000;
    return leaseResult_(state);
  }
  if (action === "markDirty") {
    const lease = requireLease_(body, state, email, now);
    lease.dirty = true;
    if (body.localHash) lease.lastLocalHash = validHash_(body.localHash);
    return { dirty: true, fencingToken: lease.fencingToken, expiresAt: lease.expiresAt };
  }
  if (action === "commitUpload") {
    const lease = requireLease_(body, state, email, now);
    const operationId = requiredText_(body.operationId, "operationId", 128);
    const version = requiredText_(body.version, "version", 128);
    const fileId = requiredText_(body.driveFileId, "driveFileId", 256);
    const sha256 = validHash_(body.sha256);
    const sizeBytes = Number(body.sizeBytes);
    if (!Number.isSafeInteger(sizeBytes) || sizeBytes <= 0 || sizeBytes > MAX_SNAPSHOT_BYTES)
      throw codedError_("SNAPSHOT_SIZE_INVALID", "Snapshot must be between 1 byte and 10 MB.");
    if (state.snapshot && state.snapshot.operationId === operationId) {
      if (state.snapshot.version !== version || state.snapshot.driveFileId !== fileId ||
          state.snapshot.sha256 !== sha256 || state.snapshot.sizeBytes !== sizeBytes ||
          state.snapshot.fencingToken !== lease.fencingToken)
        throw codedError_("OPERATION_ID_CONFLICT", "The upload operation ID was already committed with different snapshot data.");
      return { snapshot: state.snapshot, idempotent: true };
    }
    const expected = String(body.expectedBaseVersion || "");
    const current = state.snapshot ? state.snapshot.version : "";
    if (expected !== current) throw codedError_("CLOUD_VERSION_CONFLICT", "The cloud snapshot changed since this session started.");
    if (!lease.dirty) throw codedError_("SESSION_NOT_DIRTY", "No local changes were registered for this session.");
    if (version === current) throw codedError_("VERSION_NOT_ADVANCED", "A committed snapshot must advance the cloud version.");
    verifyDriveSnapshot_(branch, fileId, sha256, sizeBytes);
    state.snapshot = {
      branch: branch, version: version, driveFileId: fileId, sha256: sha256,
      sizeBytes: sizeBytes, committedAt: now, committedBy: email,
      fencingToken: lease.fencingToken, operationId: operationId
    };
    lease.dirty = false;
    lease.lastLocalHash = sha256;
    return { snapshot: state.snapshot, idempotent: false };
  }
  if (action === "resolveLocalConflict") {
    const lease = requireLease_(body, state, email, now);
    const choice = String(body.choice || "");
    if (choice !== "keep-local" && choice !== "restore-cloud")
      throw codedError_("RECOVERY_CHOICE_INVALID", "Choose keep-local or restore-cloud.");
    if (choice === "keep-local") {
      lease.dirty = true;
      lease.lastLocalHash = body.localHash ? validHash_(body.localHash) : lease.lastLocalHash;
    } else {
      lease.dirty = false;
      lease.lastLocalHash = state.snapshot ? state.snapshot.sha256 : "";
    }
    return { choice: choice, dirty: lease.dirty, committedSnapshot: state.snapshot };
  }
  if (action === "resolveRecovery") {
    const lease = requireLease_(body, state, email, now);
    if (!state.recovery || !state.recovery.required) throw codedError_("NO_RECOVERY_REQUIRED", "There is no expired dirty session to recover.");
    const choice = String(body.choice || "");
    if (choice !== "keep-local" && choice !== "restore-cloud")
      throw codedError_("RECOVERY_CHOICE_INVALID", "Choose keep-local or restore-cloud.");
    if (choice === "keep-local") {
      lease.dirty = true;
      lease.lastLocalHash = body.localHash ? validHash_(body.localHash) : state.recovery.lastLocalHash;
    } else {
      lease.dirty = false;
      lease.lastLocalHash = state.snapshot ? state.snapshot.sha256 : "";
    }
    state.recovery = null;
    return { choice: choice, dirty: lease.dirty, committedSnapshot: state.snapshot };
  }
  if (action === "release") {
    const lease = requireLease_(body, state, email, now);
    if (state.recovery && state.recovery.required) throw codedError_("RECOVERY_REQUIRED", "Resolve recovery before releasing the branch.");
    if (lease.dirty) throw codedError_("UPLOAD_REQUIRED", "Local changes must be uploaded and verified before releasing the branch.");
    state.lease = null;
    return { released: true };
  }
  throw codedError_("ACTION_UNSUPPORTED", "Unsupported coordinator action.");
}

function requireLease_(body, state, email, now) {
  const lease = state.lease;
  if (!lease || lease.expiresAt <= now) throw codedError_("LEASE_EXPIRED", "The branch lease has expired. Reacquire and follow recovery.");
  if (lease.ownerEmail !== email ||
      lease.sessionId !== String(body.sessionId || "") ||
      lease.deviceId !== String(body.deviceId || "") ||
      lease.fencingToken !== Number(body.fencingToken))
    throw codedError_("FENCING_REJECTED", "Session identity or fencing token is stale.");
  return lease;
}

function verifyDriveSnapshot_(branch, fileId, expectedHash, expectedSize) {
  const folderMap = JSON.parse(PropertiesService.getScriptProperties().getProperty("BRANCH_FOLDER_IDS_JSON") || "{}");
  const folderId = String(folderMap[branch] || "");
  if (!folderId) throw codedError_("BRANCH_FOLDER_NOT_CONFIGURED", "No approved Drive folder is configured for this branch.");
  const file = DriveApp.getFileById(fileId);
  if (file.isTrashed() || file.getSize() !== expectedSize || file.getSize() > MAX_SNAPSHOT_BYTES)
    throw codedError_("DRIVE_OBJECT_INVALID", "Uploaded Drive object is missing, trashed or has an unexpected size.");
  let inBranchFolder = false;
  const parents = file.getParents();
  while (parents.hasNext()) if (parents.next().getId() === folderId) inBranchFolder = true;
  if (!inBranchFolder) throw codedError_("DRIVE_FOLDER_MISMATCH", "Snapshot is not inside the approved branch folder.");
  const bytes = file.getBlob().getBytes();
  const digest = Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, bytes);
  const actualHash = digest.map(b => ("0" + ((b + 256) % 256).toString(16)).slice(-2)).join("");
  if (actualHash !== expectedHash) throw codedError_("DRIVE_HASH_MISMATCH", "Drive read-back SHA-256 verification failed.");
}

function readState_(branch) {
  const raw = PropertiesService.getScriptProperties().getProperty("BRANCH_STATE_" + branch);
  if (!raw) return { branch: branch, lease: null, snapshot: null, recovery: null };
  const state = JSON.parse(raw);
  return { branch: branch, lease: state.lease || null, snapshot: state.snapshot || null, recovery: state.recovery || null };
}
function writeState_(branch, state) {
  PropertiesService.getScriptProperties().setProperty("BRANCH_STATE_" + branch, JSON.stringify(state));
}
function leaseResult_(state) {
  return {
    lease: state.lease,
    snapshot: state.snapshot,
    recovery: publicRecovery_(state.recovery),
    driveFolderId: folderIdForBranch_(state.branch),
    leaseSeconds: LEASE_SECONDS
  };
}
function publicState_(state) {
  return {
    branch: state.branch,
    snapshot: state.snapshot,
    lease: state.lease ? {
      active: state.lease.expiresAt > Date.now(),
      expiresAt: state.lease.expiresAt,
      dirty: !!state.lease.dirty
    } : null,
    recovery: publicRecovery_(state.recovery)
  };
}
function publicRecovery_(recovery) {
  return recovery ? {
    required: !!recovery.required,
    expiredAt: recovery.expiredAt,
    lastLocalHash: recovery.lastLocalHash || ""
  } : null;
}
function folderIdForBranch_(branch) {
  const map = JSON.parse(PropertiesService.getScriptProperties().getProperty("BRANCH_FOLDER_IDS_JSON") || "{}");
  return String(map[branch] || "");
}
function isAuthorized_(branch, email) {
  const props = PropertiesService.getScriptProperties();
  const admins = JSON.parse(props.getProperty("ADMIN_EMAILS_JSON") || "[]").map(x => String(x).toLowerCase());
  if (admins.indexOf(email) >= 0) return true;
  const access = JSON.parse(props.getProperty("BRANCH_ACCESS_JSON") || "{}");
  return (access[branch] || []).map(x => String(x).trim().toLowerCase()).indexOf(email) >= 0;
}
function isAdmin_(email) {
  const admins = JSON.parse(PropertiesService.getScriptProperties().getProperty("ADMIN_EMAILS_JSON") || "[]");
  return admins.map(x => String(x).trim().toLowerCase()).indexOf(String(email || "").trim().toLowerCase()) >= 0;
}
function normalizeUserId_(value) {
  const userId = requiredText_(value, "userId", 64);
  if (!/^[A-Za-z0-9._-]{1,64}$/.test(userId)) throw codedError_("USER_ID_INVALID", "User ID may contain letters, numbers, dot, underscore and hyphen only.");
  return userId;
}
function readAccessRequests_() {
  const rows = JSON.parse(PropertiesService.getScriptProperties().getProperty("ACCESS_REQUESTS_JSON") || "[]");
  return rows.filter(x => x && x.status === "pending").map(x => ({
    requestId: String(x.requestId), branch: String(x.branch), userId: String(x.userId),
    email: String(x.email), submittedAt: Number(x.submittedAt)
  }));
}
function requestAccess_(body, email) {
  const branch = normalizeBranch_(body.branch);
  const userId = normalizeUserId_(body.userId);
  const props = PropertiesService.getScriptProperties();
  const rows = JSON.parse(props.getProperty("ACCESS_REQUESTS_JSON") || "[]");
  const existing = rows.find(x => x && x.status === "pending" && x.branch === branch &&
    (x.email === email || x.userId.toLowerCase() === userId.toLowerCase()));
  if (existing) return { requestId: existing.requestId, status: "pending", alreadySubmitted: true };
  if (rows.length >= 500) throw codedError_("REQUEST_QUEUE_FULL", "The access request queue is full; ask an administrator to review it.");
  const users = readBranchUsers_();
  const assigned = users[branch] || {};
  if (assigned[userId] && String(assigned[userId]).toLowerCase() !== email)
    throw codedError_("USER_ID_ALREADY_ASSIGNED", "This user ID is already assigned to another Google account.");
  const requestId = Utilities.getUuid();
  rows.push({ requestId: requestId, branch: branch, userId: userId, email: email, submittedAt: Date.now(), status: "pending" });
  props.setProperty("ACCESS_REQUESTS_JSON", JSON.stringify(rows));
  return { requestId: requestId, status: "pending", alreadySubmitted: false };
}
function readBranchUsers_() {
  return JSON.parse(PropertiesService.getScriptProperties().getProperty("BRANCH_USERS_JSON") || "{}");
}
function approveAccessRequest_(body, adminEmail) {
  const requestId = requiredText_(body.requestId, "requestId", 128);
  const props = PropertiesService.getScriptProperties();
  const rows = JSON.parse(props.getProperty("ACCESS_REQUESTS_JSON") || "[]");
  const request = rows.find(x => x && x.requestId === requestId && x.status === "pending");
  if (!request) throw codedError_("ACCESS_REQUEST_NOT_FOUND", "Pending access request was not found.");
  const folders = JSON.parse(props.getProperty("BRANCH_FOLDER_IDS_JSON") || "{}");
  if (!folders[request.branch]) throw codedError_("BRANCH_FOLDER_NOT_CONFIGURED", "Configure an Admin-owned Drive folder for this branch before approval.");
  const users = readBranchUsers_();
  users[request.branch] = users[request.branch] || {};
  const existingEmail = users[request.branch][request.userId];
  if (existingEmail && String(existingEmail).toLowerCase() !== request.email)
    throw codedError_("USER_ID_ALREADY_ASSIGNED", "This user ID is already assigned to another Google account.");
  users[request.branch][request.userId] = request.email;
  const access = JSON.parse(props.getProperty("BRANCH_ACCESS_JSON") || "{}");
  access[request.branch] = access[request.branch] || [];
  if (access[request.branch].map(x => String(x).toLowerCase()).indexOf(request.email) < 0)
    access[request.branch].push(request.email);
  request.status = "approved";
  request.reviewedAt = Date.now();
  request.reviewedBy = adminEmail;
  props.setProperty("BRANCH_USERS_JSON", JSON.stringify(users));
  props.setProperty("BRANCH_ACCESS_JSON", JSON.stringify(access));
  props.setProperty("ACCESS_REQUESTS_JSON", JSON.stringify(rows));
  return { approved: true, branch: request.branch, userId: request.userId, email: request.email };
}
function rejectAccessRequest_(body, adminEmail) {
  const requestId = requiredText_(body.requestId, "requestId", 128);
  const props = PropertiesService.getScriptProperties();
  const rows = JSON.parse(props.getProperty("ACCESS_REQUESTS_JSON") || "[]");
  const request = rows.find(x => x && x.requestId === requestId && x.status === "pending");
  if (!request) throw codedError_("ACCESS_REQUEST_NOT_FOUND", "Pending access request was not found.");
  request.status = "rejected";
  request.reviewedAt = Date.now();
  request.reviewedBy = adminEmail;
  props.setProperty("ACCESS_REQUESTS_JSON", JSON.stringify(rows));
  return { rejected: true, branch: request.branch, userId: request.userId, email: request.email };
}

function adminPendingAccessRequests() {
  const email = String(Session.getActiveUser().getEmail() || "").trim().toLowerCase();
  if (!isAdmin_(email)) throw codedError_("ADMIN_REQUIRED", "Only a configured coordinator admin can review access requests.");
  return readAccessRequests_();
}
function adminApproveAccessRequest(requestId) {
  const email = String(Session.getActiveUser().getEmail() || "").trim().toLowerCase();
  if (!isAdmin_(email)) throw codedError_("ADMIN_REQUIRED", "Only a configured coordinator admin can approve access requests.");
  const lock = LockService.getScriptLock();
  if (!lock.tryLock(25000)) throw codedError_("COORDINATOR_BUSY", "Coordinator is busy; retry shortly.");
  try { return approveAccessRequest_({ requestId: requestId }, email); }
  finally { lock.releaseLock(); }
}
function adminRejectAccessRequest(requestId) {
  const email = String(Session.getActiveUser().getEmail() || "").trim().toLowerCase();
  if (!isAdmin_(email)) throw codedError_("ADMIN_REQUIRED", "Only a configured coordinator admin can reject access requests.");
  const lock = LockService.getScriptLock();
  if (!lock.tryLock(25000)) throw codedError_("COORDINATOR_BUSY", "Coordinator is busy; retry shortly.");
  try { return rejectAccessRequest_({ requestId: requestId }, email); }
  finally { lock.releaseLock(); }
}

function normalizeBranch_(value) {
  const branch = String(value || "").trim();
  if (!BRANCH_RE.test(branch)) throw new Error("A valid branch ID is required.");
  return branch;
}
function requiredText_(value, name, max) {
  const text = String(value || "").trim();
  if (!text || text.length > max || /[\u0000-\u001f]/.test(text)) throw new Error(name + " is invalid.");
  return text;
}
function validHash_(value) {
  const hash = String(value || "").trim().toLowerCase();
  if (!/^[a-f0-9]{64}$/.test(hash)) throw codedError_("HASH_INVALID", "A lowercase SHA-256 hash is required.");
  return hash;
}
function codedError_(code, message) { const err = new Error(message); err.code = code; return err; }
function json_(value) {
  return ContentService.createTextOutput(JSON.stringify(value)).setMimeType(ContentService.MimeType.JSON);
}
