/**
 * Pure PeerJS/MyRemote signaling hub core, decoupled from Cloudflare Durable Object primitives
 * so it can be unit-tested offline and safely rebuilt after WebSocket hibernation wakeups.
 */

export const MAX_PAYLOAD_BYTES = 256 * 1024; // matches WebRtcPeerTransport.cs 256 KB limit
export const MAX_PEERS_PER_ROOM = 10_000;
export const RATE_LIMIT_WINDOW_MS = 10_000;
export const RATE_LIMIT_MAX_MSGS = 60;

const PEER_ID_RE = /^[A-Za-z0-9_-]{3,64}$/;
const TOKEN_RE = /^[A-Za-z0-9_-]{8,64}$/;
const FORWARDABLE_TYPES = new Set(["OFFER", "ANSWER", "CANDIDATE", "LEAVE"]);

export function isValidPeerId(id) {
  return typeof id === "string" && PEER_ID_RE.test(id);
}

export function isValidToken(token) {
  return typeof token === "string" && TOKEN_RE.test(token);
}

export function utf8ByteLength(text) {
  return new TextEncoder().encode(text).byteLength;
}

export class SignalingCore {
  constructor(nowFn = () => Date.now()) {
    this._now = nowFn;
    /** @type {Map<string, { socket: any, token: string, rateCount: number, rateWindowStart: number }>} */
    this._peers = new Map();
    /** @type {Map<any, string>} */
    this._socketToId = new Map();
  }

  get peerCount() {
    return this._peers.size;
  }

  /**
   * Rehydrates in-memory indexes from surviving hibernated WebSockets.
   * Each entry provides { socket, id, token }.
   */
  restore(entries) {
    this._peers.clear();
    this._socketToId.clear();
    const now = this._now();
    for (const item of entries) {
      if (!item || !isValidPeerId(item.id) || !isValidToken(item.token)) continue;
      this._peers.set(item.id, {
        socket: item.socket,
        token: item.token,
        rateCount: 0,
        rateWindowStart: now
      });
      this._socketToId.set(item.socket, item.id);
    }
  }

  /**
   * Registers an incoming WebSocket connection.
   * - Same peer ID + same token replaces any stale socket cleanly (avoids 60s ID-TAKEN lockouts).
   * - Same peer ID + different token rejects with ID-TAKEN.
   */
  register(socket, id, token) {
    if (!isValidPeerId(id)) {
      return { ok: false, errorType: "ERROR", message: "Invalid peer id" };
    }
    if (!isValidToken(token)) {
      return { ok: false, errorType: "ERROR", message: "Invalid signaling token" };
    }

    const existing = this._peers.get(id);
    if (existing && existing.socket !== socket) {
      if (existing.token !== token) {
        return { ok: false, errorType: "ID-TAKEN", message: "ID is taken" };
      }
      this._socketToId.delete(existing.socket);
      try {
        existing.socket.close(4001, "Replaced by reconnect");
      } catch {
        // Ignore already-closed stale sockets.
      }
    } else if (!existing && this._peers.size >= MAX_PEERS_PER_ROOM) {
      return { ok: false, errorType: "ERROR", message: "Signaling room at capacity" };
    }

    this._peers.set(id, {
      socket,
      token,
      rateCount: 0,
      rateWindowStart: this._now()
    });
    this._socketToId.set(socket, id);
    return { ok: true, id, token };
  }

  unregister(socket) {
    const id = this._socketToId.get(socket);
    if (!id) return null;
    this._socketToId.delete(socket);
    const entry = this._peers.get(id);
    // Only remove peer entry if this socket is still the active one (guards against reconnect races).
    if (entry && entry.socket === socket) {
      this._peers.delete(id);
      return id;
    }
    return null;
  }

  /**
   * Processes one raw signaling message from `socket`.
   * Returns an array of `{ targetSocket, text }` deliveries.
   */
  handleMessage(socket, rawText) {
    const senderId = this._socketToId.get(socket);
    if (!senderId) return [];

    const entry = this._peers.get(senderId);
    if (!entry) return [];

    if (typeof rawText !== "string" || utf8ByteLength(rawText) > MAX_PAYLOAD_BYTES) {
      return [{
        targetSocket: socket,
        text: JSON.stringify({ type: "ERROR", payload: { msg: "Signaling message too large" } })
      }];
    }

    const now = this._now();
    if (now - entry.rateWindowStart >= RATE_LIMIT_WINDOW_MS) {
      entry.rateWindowStart = now;
      entry.rateCount = 0;
    }
    entry.rateCount += 1;
    if (entry.rateCount > RATE_LIMIT_MAX_MSGS) {
      return [{
        targetSocket: socket,
        text: JSON.stringify({ type: "ERROR", payload: { msg: "Rate limit exceeded" } })
      }];
    }

    let msg;
    try {
      msg = JSON.parse(rawText);
    } catch {
      return [];
    }
    if (!msg || typeof msg !== "object" || typeof msg.type !== "string") return [];

    if (msg.type === "HEARTBEAT" || msg.type === "PING") {
      return [];
    }

    if (!FORWARDABLE_TYPES.has(msg.type)) {
      return [];
    }

    const dst = msg.dst;
    if (!isValidPeerId(dst)) {
      return [{
        targetSocket: socket,
        text: JSON.stringify({ type: "ERROR", payload: { msg: "Invalid destination peer id" } })
      }];
    }

    const target = this._peers.get(dst);
    if (!target) {
      // Immediately notify caller that destination peer is offline instead of waiting for timeout.
      return [{
        targetSocket: socket,
        text: JSON.stringify({ type: "EXPIRE", src: dst })
      }];
    }

    // Never trust client-supplied src; always stamp authenticated senderId.
    const outbound = {
      type: msg.type,
      src: senderId,
      dst
    };
    if (msg.payload !== undefined) {
      outbound.payload = msg.payload;
    }

    return [{
      targetSocket: target.socket,
      text: JSON.stringify(outbound)
    }];
  }
}
