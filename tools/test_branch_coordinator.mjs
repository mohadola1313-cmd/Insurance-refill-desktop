import assert from "node:assert/strict";
import fs from "node:fs";
import vm from "node:vm";
import crypto from "node:crypto";

const properties = new Map([
  ["BRANCH_ACCESS_JSON", JSON.stringify({P0661:["user@example.com"]})],
  ["BRANCH_FOLDER_IDS_JSON", JSON.stringify({P0661:"folder-1"})],
  ["ADMIN_EMAILS_JSON", JSON.stringify(["admin@example.com"])]
]);
let activeEmail = "user@example.com";
let fileBytes = Buffer.from("synthetic snapshot");
const folder = {getId:()=> "folder-1"};
const file = {
  isTrashed:()=>false, getSize:()=>fileBytes.length,
  getParents:()=>{let consumed=false; return {hasNext:()=>!consumed,next:()=>{consumed=true;return folder}}},
  getBlob:()=>({getBytes:()=>Array.from(fileBytes)})
};
const context = {
  console, Date, JSON, Math, Number, String, RegExp, Error,
  Session:{getActiveUser:()=>({getEmail:()=>activeEmail})},
  PropertiesService:{getScriptProperties:()=>({
    getProperty:k=>properties.has(k)?properties.get(k):null,
    setProperty:(k,v)=>properties.set(k,v)
  })},
  LockService:{getScriptLock:()=>({tryLock:()=>true,releaseLock:()=>{}})},
  DriveApp:{getFileById:()=>file},
  Utilities:{
    DigestAlgorithm:{SHA_256:"SHA_256"},
    computeDigest:(_alg,bytes)=>Array.from(crypto.createHash("sha256").update(Buffer.from(bytes)).digest()).map(b=>b>127?b-256:b),
    getUuid:()=>"request-1"
  },
  ContentService:{MimeType:{JSON:"application/json"},createTextOutput:s=>({setMimeType:()=>({text:s})})}
};
vm.createContext(context);
vm.runInContext(fs.readFileSync(new URL("../coordinator/Code.gs", import.meta.url),"utf8"),context);

function call(body) {
  const out=context.doPost({postData:{contents:JSON.stringify(body)}});
  return JSON.parse(out.text);
}
activeEmail = "new.user@example.com";
let access = context.coordinatorApi({action:"requestAccess",branch:"P0661",userId:"new.user"});
assert.equal(access.ok,true);
assert.equal(access.result.status,"pending");
const requestId = access.result.requestId;
activeEmail = "admin@example.com";
access = context.coordinatorApi({action:"adminListAccessRequests"});
assert.equal(access.ok,true);
assert.equal(access.result.requests.length,1);
access = context.coordinatorApi({action:"adminApproveAccessRequest",requestId});
assert.equal(access.ok,true);
assert.equal(access.result.approved,true);
activeEmail = "new.user@example.com";
access = context.coordinatorApi({action:"signIn",branch:"P0661",userId:"new.user"});
assert.equal(access.ok,true);
assert.equal(access.result.email,"new.user@example.com");
assert.equal(access.result.driveFolderId,"folder-1");
activeEmail = "user@example.com";
const base={branch:"P0661",sessionId:"session-A",deviceId:"device-A"};
// API Executable entry point returns a JSON-compatible object for scripts.run.
const apiState=context.coordinatorApi({...base,action:"state"});
assert.equal(apiState.ok,true);
assert.equal(apiState.state.branch,"P0661");
let r=call({...base,action:"acquire"});
assert.equal(r.ok,true);
const fence=r.result.lease.fencingToken;
assert.equal(r.result.lease.ownerEmail,"user@example.com");
assert.equal(r.result.snapshot,null);
assert.equal(r.result.driveFolderId,"folder-1");
const publicState=call({...base,action:"state"});
assert.equal(publicState.ok,true);
assert.equal(publicState.state.lease.active,true);
assert.equal("sessionId" in publicState.state.lease,false);
assert.equal("fencingToken" in publicState.state.lease,false);

r=call({...base,action:"markDirty",fencingToken:fence,localHash:"a".repeat(64)});
assert.equal(r.ok,true);
r=call({...base,action:"release",fencingToken:fence});
assert.equal(r.code,"UPLOAD_REQUIRED");
assert.match(r.message,/upload/i);

// A second device cannot steal a live lease.
r=call({...base,sessionId:"session-B",deviceId:"device-B",action:"acquire"});
assert.equal(r.code,"BRANCH_IN_USE");
assert.match(r.message,/active session/i);

// Expire the lease to simulate an abnormal exit; the next owner receives recovery.
const stored=JSON.parse(properties.get("BRANCH_STATE_P0661"));
stored.lease.expiresAt=Date.now()-1;
properties.set("BRANCH_STATE_P0661",JSON.stringify(stored));
r=call({...base,sessionId:"session-B",deviceId:"device-B",action:"acquire"});
assert.equal(r.ok,true);
const fenceB=r.result.lease.fencingToken;
assert.ok(fenceB>fence);
assert.equal(r.result.recovery.required,true);

// Old fencing token is rejected.
r=call({...base,action:"heartbeat",fencingToken:fence});
assert.equal(r.code,"FENCING_REJECTED");
assert.match(r.message,/stale/i);

// Recovery must be explicit before release.
r=call({...base,sessionId:"session-B",deviceId:"device-B",action:"resolveRecovery",fencingToken:fenceB,choice:"restore-cloud"});
assert.equal(r.ok,true);
r=call({...base,sessionId:"session-B",deviceId:"device-B",action:"release",fencingToken:fenceB});
assert.equal(r.ok,true);

// A verified Drive object advances the committed pointer atomically.
r=call({...base,sessionId:"session-C",deviceId:"device-C",action:"acquire"});
assert.equal(r.ok,true);
const fenceC=r.result.lease.fencingToken;
r=call({...base,sessionId:"session-C",deviceId:"device-C",action:"markDirty",fencingToken:fenceC});
assert.equal(r.ok,true);
const hash=crypto.createHash("sha256").update(fileBytes).digest("hex");
r=call({...base,sessionId:"session-C",deviceId:"device-C",action:"commitUpload",
  fencingToken:fenceC,expectedBaseVersion:"",version:"v1",operationId:"op-1",
  driveFileId:"snapshot-1",sha256:hash,sizeBytes:fileBytes.length});
assert.equal(r.ok,true);
assert.equal(r.result.snapshot.version,"v1");
// Retry after a lost HTTP response must be idempotent even though the base version advanced.
r=call({...base,sessionId:"session-C",deviceId:"device-C",action:"commitUpload",
  fencingToken:fenceC,expectedBaseVersion:"",version:"v1",operationId:"op-1",
  driveFileId:"snapshot-1",sha256:hash,sizeBytes:fileBytes.length});
assert.equal(r.ok,true);
assert.equal(r.result.idempotent,true);
r=call({...base,sessionId:"session-C",deviceId:"device-C",action:"release",fencingToken:fenceC});
assert.equal(r.ok,true);

// Stale base versions cannot overwrite the committed pointer.
r=call({...base,sessionId:"session-D",deviceId:"device-D",action:"acquire"});
const fenceD=r.result.lease.fencingToken;
r=call({...base,sessionId:"session-D",deviceId:"device-D",action:"markDirty",fencingToken:fenceD});
assert.equal(r.ok,true);
r=call({...base,sessionId:"session-D",deviceId:"device-D",action:"commitUpload",
  fencingToken:fenceD,expectedBaseVersion:"",version:"v2",operationId:"op-2",
  driveFileId:"snapshot-2",sha256:hash,sizeBytes:fileBytes.length});
assert.equal(r.code,"CLOUD_VERSION_CONFLICT");

console.log("Branch coordinator protocol tests passed.");
