const test = require("node:test");
const assert = require("node:assert/strict");
const crypto = require("node:crypto");
const {
  PBKDF2_ITERATIONS, HASH_BYTES, SALT_BYTES,
  normalizeUserId, uidForUser, verifyPassword, validateCredentialRecord
} = require("../auth-core");

test("user identifiers are normalized case-insensitively", () => {
  assert.equal(normalizeUserId("  Branch-A  "), "branch-a");
  assert.equal(uidForUser("Branch-A"), uidForUser(" branch-a "));
});

test("PBKDF2 verifier accepts the correct password and rejects a wrong one", () => {
  const password = "test-password-2026";
  const salt = crypto.randomBytes(SALT_BYTES);
  const hash = crypto.pbkdf2Sync(password, salt, PBKDF2_ITERATIONS, HASH_BYTES, "sha256");
  assert.equal(verifyPassword(password, hash.toString("base64"), salt.toString("base64")), true);
  assert.equal(verifyPassword("wrong-password", hash.toString("base64"), salt.toString("base64")), false);
});

test("malformed hash or salt is rejected", () => {
  assert.equal(verifyPassword("password", "not-a-hash", "not-a-salt"), false);
});

test("credential records reject unassigned branch accounts", () => {
  const salt = crypto.randomBytes(SALT_BYTES).toString("base64");
  const hash = crypto.randomBytes(HASH_BYTES).toString("base64");
  assert.throws(() => validateCredentialRecord({
    userId: "Branch 1", passwordHash: hash, passwordSalt: salt,
    role: "user", approval: "approved", branch: ""
  }), /branch assignment/);
});
