const crypto = require("node:crypto");

const PBKDF2_ITERATIONS = 210000;
const HASH_BYTES = 32;
const SALT_BYTES = 16;

function normalizeUserId(value) {
  const userId = String(value ?? "").trim();
  if (userId.length < 2 || userId.length > 50) {
    throw new Error("User ID must contain 2 to 50 characters.");
  }
  return userId.toLocaleLowerCase("en-US");
}

function uidForUser(value) {
  const normalized = normalizeUserId(value);
  return "local_" + crypto.createHash("sha256").update(normalized, "utf8").digest("hex").slice(0, 40);
}

function decodeCredential(hashText, saltText) {
  const hash = Buffer.from(String(hashText ?? ""), "base64");
  const salt = Buffer.from(String(saltText ?? ""), "base64");
  if (hash.length !== HASH_BYTES || salt.length !== SALT_BYTES) {
    throw new Error("Invalid stored credential material.");
  }
  return { hash, salt };
}

function verifyPassword(password, hashText, saltText) {
  try {
    if (typeof password !== "string" || password.length < 1 || password.length > 128) return false;
    const { hash, salt } = decodeCredential(hashText, saltText);
    const actual = crypto.pbkdf2Sync(password, salt, PBKDF2_ITERATIONS, HASH_BYTES, "sha256");
    return crypto.timingSafeEqual(actual, hash);
  } catch {
    return false;
  }
}

function validateCredentialRecord(user) {
  const userId = String(user?.userId ?? "").trim();
  if (userId.length < 2 || userId.length > 50) throw new Error("A user record contains an invalid User ID.");
  decodeCredential(user.passwordHash, user.passwordSalt);
  const role = String(user.role ?? "").toLowerCase();
  if (role !== "admin" && role !== "user" && role !== "branch") {
    throw new Error("A user record contains an unsupported role.");
  }
  const approval = String(user.approval ?? "").toLowerCase();
  if (!["approved", "pending", "rejected"].includes(approval)) {
    throw new Error("A user record contains an invalid approval state.");
  }
  if (role !== "admin" && !String(user.branch ?? "").trim()) {
    throw new Error("A branch account must have a branch assignment.");
  }
  return {
    userId,
    normalizedUserId: normalizeUserId(userId),
    uid: uidForUser(userId),
    passwordHash: user.passwordHash,
    passwordSalt: user.passwordSalt,
    role: role === "admin" ? "admin" : "branch",
    localRole: role,
    approval,
    branch: role === "admin" ? "" : String(user.branch).trim(),
    enabled: approval === "approved"
  };
}

module.exports = {
  PBKDF2_ITERATIONS,
  HASH_BYTES,
  SALT_BYTES,
  normalizeUserId,
  uidForUser,
  verifyPassword,
  validateCredentialRecord
};
