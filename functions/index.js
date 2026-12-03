const admin = require("firebase-admin");
const crypto = require("node:crypto");
const { onRequest } = require("firebase-functions/v2/https");
const { defineSecret } = require("firebase-functions/params");
const {
  normalizeUserId,
  uidForUser,
  verifyPassword,
  validateCredentialRecord
} = require("./auth-core");

admin.initializeApp();
const db = admin.firestore();
const auth = admin.auth();
const BOOTSTRAP_SECRET = defineSecret("DESKTOP_AUTH_BOOTSTRAP_SECRET");
const LOCAL_USERS = "desktopPortalLocalUsers";
const USER_PROFILES = "desktopPortalUsers";
const SYSTEM = "desktopPortalSystem";
const RATE_LIMITS = "desktopPortalAuthRateLimits";

function send(res, status, body) {
  res.set("Cache-Control", "no-store, no-cache, must-revalidate");
  res.set("Pragma", "no-cache");
  res.status(status).json(body);
}

function safeSecretMatch(candidate, expected) {
  const a = Buffer.from(String(candidate ?? ""), "utf8");
  const b = Buffer.from(String(expected ?? ""), "utf8");
  return a.length > 0 && a.length === b.length && crypto.timingSafeEqual(a, b);
}

async function ensureAuthUser(uid, displayName, enabled) {
  try {
    await auth.getUser(uid);
    await auth.updateUser(uid, { displayName, disabled: !enabled });
  } catch (error) {
    if (error.code !== "auth/user-not-found") throw error;
    try {
      await auth.createUser({ uid, displayName, disabled: !enabled });
    } catch (createError) {
      if (createError.code !== "auth/uid-already-exists") throw createError;
      await auth.updateUser(uid, { displayName, disabled: !enabled });
    }
  }
}

async function issueCustomToken(record) {
  const uid = uidForUser(record.userId);
  const role = String(record.role).toLowerCase() === "admin" ? "admin" : "branch";
  const branch = role === "admin" ? "" : String(record.branch ?? "").trim();
  await ensureAuthUser(uid, record.userId, true);
  await db.collection(USER_PROFILES).doc(uid).set({
    role,
    branch,
    enabled: true,
    localUserId: record.userId,
    authSource: "local-account",
    updatedAt: admin.firestore.FieldValue.serverTimestamp()
  }, { merge: true });
  const customToken = await auth.createCustomToken(uid, {
    role,
    branch,
    localUserId: record.userId
  });
  return { customToken, user: { userId: record.userId, role, branch } };
}

function rateKey(userId, ip) {
  return crypto.createHash("sha256")
    .update(normalizeUserId(userId) + "|" + String(ip ?? "unknown"))
    .digest("hex");
}

async function assertNotRateLimited(key) {
  const ref = db.collection(RATE_LIMITS).doc(key);
  const snap = await ref.get();
  if (!snap.exists) return;
  const lockedUntil = snap.get("lockedUntil");
  if (lockedUntil && lockedUntil.toMillis() > Date.now()) {
    const seconds = Math.max(1, Math.ceil((lockedUntil.toMillis() - Date.now()) / 1000));
    const error = new Error("Too many failed sign-in attempts. Try again in " + seconds + " seconds.");
    error.status = 429;
    throw error;
  }
}

async function recordFailedAttempt(key) {
  const ref = db.collection(RATE_LIMITS).doc(key);
  await db.runTransaction(async tx => {
    const snap = await tx.get(ref);
    const now = Date.now();
    const oldLock = snap.exists ? snap.get("lockedUntil") : null;
    if (oldLock && oldLock.toMillis() > now) return;
    const oldCount = snap.exists ? Number(snap.get("count") || 0) : 0;
    const count = oldCount + 1;
    tx.set(ref, {
      count: count >= 5 ? 0 : count,
      lockedUntil: count >= 5 ? admin.firestore.Timestamp.fromMillis(now + 15 * 60 * 1000) : null,
      updatedAt: admin.firestore.FieldValue.serverTimestamp()
    });
  });
}

async function clearFailedAttempts(key) {
  await db.collection(RATE_LIMITS).doc(key).delete().catch(() => {});
}

async function handleBootstrap(req, res) {
  const { bootstrapKey, userId, passwordHash, passwordSalt } = req.body ?? {};
  if (!safeSecretMatch(bootstrapKey, BOOTSTRAP_SECRET.value())) {
    return send(res, 403, { error: "The one-time administrator bootstrap key is invalid." });
  }
  let normalized;
  try {
    normalized = normalizeUserId(userId);
    const credential = validateCredentialRecord({
      userId,
      passwordHash,
      passwordSalt,
      role: "admin",
      approval: "approved",
      branch: ""
    });
    const bootstrapRef = db.collection(SYSTEM).doc("authBootstrap");
    const adminQuery = db.collection(LOCAL_USERS).where("role", "==", "admin").limit(1);
    const record = {
      userId: credential.userId,
      normalizedUserId: normalized,
      passwordHash: credential.passwordHash,
      passwordSalt: credential.passwordSalt,
      role: "admin",
      approval: "approved",
      branch: "",
      enabled: true,
      updatedAt: admin.firestore.FieldValue.serverTimestamp()
    };
    await db.runTransaction(async tx => {
      const bootstrapSnap = await tx.get(bootstrapRef);
      const adminSnap = await tx.get(adminQuery);
      if ((bootstrapSnap.exists && bootstrapSnap.get("completed") === true) || !adminSnap.empty) {
        const conflict = new Error("Central administrator enrollment has already been completed.");
        conflict.status = 409;
        throw conflict;
      }
      tx.set(db.collection(LOCAL_USERS).doc(credential.uid), record);
      tx.set(db.collection(USER_PROFILES).doc(credential.uid), {
        role: "admin", branch: "", enabled: true, localUserId: credential.userId,
        authSource: "local-account", updatedAt: admin.firestore.FieldValue.serverTimestamp()
      });
      tx.set(bootstrapRef, {
        completed: true, adminUid: credential.uid,
        completedAt: admin.firestore.FieldValue.serverTimestamp()
      });
    });
    return send(res, 200, await issueCustomToken(record));
  } catch (error) {
    console.error("Administrator bootstrap failed:", error.message);
    return send(res, error.status || 400, { error: error.message || "Administrator bootstrap failed." });
  }
}

async function handleLogin(req, res) {
  const { userId, password } = req.body ?? {};
  let key;
  try {
    const normalized = normalizeUserId(userId);
    key = rateKey(normalized, req.ip);
    await assertNotRateLimited(key);
    const uid = uidForUser(normalized);
    const snap = await db.collection(LOCAL_USERS).doc(uid).get();
    if (!snap.exists) {
      await recordFailedAttempt(key);
      return send(res, 404, { error: "This local account has not been synchronized by the central Admin yet." });
    }
    const record = snap.data();
    if (record.enabled !== true || record.approval !== "approved") {
      return send(res, 403, { error: "This account is not approved or has been disabled by the central Admin." });
    }
    if (!verifyPassword(password, record.passwordHash, record.passwordSalt)) {
      await recordFailedAttempt(key);
      return send(res, 401, { error: "Incorrect User ID or password." });
    }
    await clearFailedAttempts(key);
    return send(res, 200, await issueCustomToken(record));
  } catch (error) {
    if (error.status === 429) return send(res, 429, { error: error.message });
    return send(res, 400, { error: error.message || "Central sign-in failed." });
  }
}

async function handleSyncUsers(req, res) {
  try {
    const header = String(req.headers.authorization ?? "");
    if (!header.startsWith("Bearer ")) return send(res, 401, { error: "Admin cloud session is required." });
    const decoded = await auth.verifyIdToken(header.slice(7));
    if (decoded.role !== "admin" || !decoded.localUserId) {
      return send(res, 403, { error: "Only the central Admin can synchronize local accounts." });
    }
    const input = req.body?.users;
    if (!Array.isArray(input) || input.length < 1 || input.length > 5000) {
      return send(res, 400, { error: "The account directory must contain between 1 and 5000 records." });
    }
    const users = input.map(validateCredentialRecord);
    const ids = new Set();
    for (const user of users) {
      if (ids.has(user.normalizedUserId)) return send(res, 400, { error: "Duplicate local User IDs were found." });
      ids.add(user.normalizedUserId);
      if (user.role === "admin" && user.normalizedUserId !== normalizeUserId(decoded.localUserId)) {
        return send(res, 403, { error: "The synchronized directory cannot create or replace another Admin account." });
      }
    }
    const admins = users.filter(x => x.role === "admin");
    if (admins.length !== 1 || admins[0].normalizedUserId !== normalizeUserId(decoded.localUserId)) {
      return send(res, 403, { error: "The synchronized directory must contain the currently authenticated Admin account." });
    }

    const existing = await db.collection(LOCAL_USERS).get();
    const activeIds = new Set(users.map(x => x.uid));
    const operations = [];
    for (const user of users) {
      operations.push({
        ref: db.collection(LOCAL_USERS).doc(user.uid),
        data: {
          userId: user.userId, normalizedUserId: user.normalizedUserId,
          passwordHash: user.passwordHash, passwordSalt: user.passwordSalt,
          role: user.role, approval: user.approval, branch: user.branch,
          enabled: user.enabled, updatedAt: admin.firestore.FieldValue.serverTimestamp()
        }
      });
      operations.push({
        ref: db.collection(USER_PROFILES).doc(user.uid),
        data: {
          role: user.role, branch: user.branch, enabled: user.enabled,
          localUserId: user.userId, authSource: "local-account",
          updatedAt: admin.firestore.FieldValue.serverTimestamp()
        }
      });
    }
    for (const doc of existing.docs) {
      if (activeIds.has(doc.id)) continue;
      const stale = doc.data();
      operations.push({
        ref: doc.ref,
        data: { ...stale, enabled: false, approval: "rejected", updatedAt: admin.firestore.FieldValue.serverTimestamp() }
      });
      operations.push({
        ref: db.collection(USER_PROFILES).doc(doc.id),
        data: { role: stale.role === "admin" ? "admin" : "branch", branch: stale.branch || "", enabled: false,
          localUserId: stale.userId || "", authSource: "local-account",
          updatedAt: admin.firestore.FieldValue.serverTimestamp() }
      });
    }
    for (let i = 0; i < operations.length; i += 400) {
      const batch = db.batch();
      for (const op of operations.slice(i, i + 400)) batch.set(op.ref, op.data, { merge: true });
      await batch.commit();
    }
    for (const user of users) await ensureAuthUser(user.uid, user.userId, user.enabled);
    for (const doc of existing.docs) {
      if (!activeIds.has(doc.id)) {
        await auth.updateUser(doc.id, { disabled: true }).catch(error => {
          if (error.code !== "auth/user-not-found") throw error;
        });
      }
    }
    return send(res, 200, { synchronized: users.length, disabled: existing.docs.filter(x => !activeIds.has(x.id)).length });
  } catch (error) {
    console.error("Local account synchronization failed:", error.message);
    return send(res, 400, { error: error.message || "Local account synchronization failed." });
  }
}

exports.desktopAuth = onRequest({
  region: "us-central1",
  timeoutSeconds: 60,
  memory: "256MiB",
  maxInstances: 10,
  secrets: [BOOTSTRAP_SECRET]
}, async (req, res) => {
  if (req.method !== "POST") return send(res, 405, { error: "POST is required." });
  const path = String(req.path || "/").replace(/\/+$/, "") || "/";
  if (path === "/login") return handleLogin(req, res);
  if (path === "/bootstrap-admin") return handleBootstrap(req, res);
  if (path === "/sync-users") return handleSyncUsers(req, res);
  return send(res, 404, { error: "Unknown authentication endpoint." });
});
