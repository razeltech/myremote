import test from "node:test";
import assert from "node:assert/strict";
import { MAX_PAYLOAD_BYTES, RATE_LIMIT_MAX_MSGS, SignalingCore } from "../src/core.js";

function makeSocket() {
  const sent = [];
  const closed = [];
  return {
    sent,
    closed,
    send(text) {
      sent.push(JSON.parse(text));
    },
    close(code, reason) {
      closed.push({ code, reason });
    }
  };
}

test("rejects invalid peer ids and short tokens", () => {
  const core = new SignalingCore();
  assert.equal(core.register(makeSocket(), "x", "validtoken123").ok, false);
  assert.equal(core.register(makeSocket(), "../evil", "validtoken123").ok, false);
  assert.equal(core.register(makeSocket(), "myremote-482910334", "short").ok, false);
});

test("replaces stale socket on same-token reconnect and rejects mismatched token with ID-TAKEN", () => {
  const core = new SignalingCore();
  const ws1 = makeSocket();
  const ws2 = makeSocket();
  const ws3 = makeSocket();

  assert.equal(core.register(ws1, "myremote-482910334", "token_aaaa1111").ok, true);

  // Different token -> ID-TAKEN
  const conflict = core.register(ws2, "myremote-482910334", "token_bbbb2222");
  assert.equal(conflict.ok, false);
  assert.equal(conflict.errorType, "ID-TAKEN");

  // Same token reconnect -> replaces ws1 cleanly
  const reconnect = core.register(ws3, "myremote-482910334", "token_aaaa1111");
  assert.equal(reconnect.ok, true);
  assert.equal(ws1.closed.length, 1);
  assert.equal(ws1.closed[0].code, 4001);

  // Late close event from ws1 must NOT unregister ws3
  assert.equal(core.unregister(ws1), null);
  assert.equal(core.peerCount, 1);
});

test("forwards OFFER/ANSWER/CANDIDATE, enforces authenticated src, and returns EXPIRE for offline dst", () => {
  const core = new SignalingCore();
  const host = makeSocket();
  const viewer = makeSocket();

  core.register(host, "myremote-111222333", "hosttoken1234");
  core.register(viewer, "myremote-444555666", "viewtoken1234");

  // Spoofed src must be overwritten by authenticated sender id
  const offerDeliveries = core.handleMessage(
    viewer,
    JSON.stringify({
      type: "OFFER",
      src: "myremote-999999999",
      dst: "myremote-111222333",
      payload: { sdp: "v=0...", connectionId: "c1" }
    })
  );
  assert.equal(offerDeliveries.length, 1);
  assert.equal(offerDeliveries[0].targetSocket, host);
  const forwarded = JSON.parse(offerDeliveries[0].text);
  assert.equal(forwarded.src, "myremote-444555666");
  assert.equal(forwarded.dst, "myremote-111222333");
  assert.equal(forwarded.payload.sdp, "v=0...");

  // Offline peer -> immediate EXPIRE back to sender
  const offline = core.handleMessage(
    viewer,
    JSON.stringify({ type: "OFFER", dst: "myremote-000000000", payload: {} })
  );
  assert.equal(offline.length, 1);
  assert.equal(offline[0].targetSocket, viewer);
  assert.deepEqual(JSON.parse(offline[0].text), { type: "EXPIRE", src: "myremote-000000000" });
});

test("enforces max payload size and per-connection rate limit", () => {
  let now = 1_000_000;
  const core = new SignalingCore(() => now);
  const a = makeSocket();
  const b = makeSocket();
  core.register(a, "myremote-111111111", "tokenaaaa1111");
  core.register(b, "myremote-222222222", "tokenbbbb2222");

  const huge = "x".repeat(MAX_PAYLOAD_BYTES + 10);
  const bigRes = core.handleMessage(a, huge);
  assert.equal(bigRes.length, 1);
  assert.equal(JSON.parse(bigRes[0].text).type, "ERROR");

  for (let i = 0; i < RATE_LIMIT_MAX_MSGS; i++) {
    const okRes = core.handleMessage(a, JSON.stringify({ type: "CANDIDATE", dst: "myremote-222222222", payload: {} }));
    assert.equal(okRes[0].targetSocket, b);
  }
  const limited = core.handleMessage(a, JSON.stringify({ type: "CANDIDATE", dst: "myremote-222222222", payload: {} }));
  assert.equal(limited[0].targetSocket, a);
  assert.match(JSON.parse(limited[0].text).payload.msg, /Rate limit/);

  // Window resets after 10 seconds
  now += 10_500;
  const resetRes = core.handleMessage(a, JSON.stringify({ type: "CANDIDATE", dst: "myremote-222222222", payload: {} }));
  assert.equal(resetRes[0].targetSocket, b);
});

test("restores peer map cleanly after Durable Object hibernation wakeup", () => {
  const core = new SignalingCore();
  const wsA = makeSocket();
  const wsB = makeSocket();

  core.restore([
    { socket: wsA, id: "myremote-123123123", token: "tok_a_12345" },
    { socket: wsB, id: "myremote-456456456", token: "tok_b_67890" }
  ]);
  assert.equal(core.peerCount, 2);

  const res = core.handleMessage(wsA, JSON.stringify({ type: "ANSWER", dst: "myremote-456456456", payload: { sdp: "ok" } }));
  assert.equal(res.length, 1);
  assert.equal(res[0].targetSocket, wsB);
  assert.equal(JSON.parse(res[0].text).src, "myremote-123123123");
});
