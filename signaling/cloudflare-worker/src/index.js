import { DurableObject } from "cloudflare:workers";
import { SignalingCore } from "./core.js";

const ROOM_NAME = "global-v1";

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === "/health") {
      const stub = env.SIGNALING_ROOM.get(env.SIGNALING_ROOM.idFromName(ROOM_NAME));
      return stub.fetch(request);
    }

    if (url.pathname === "/peerjs" || url.pathname === "/") {
      const upgrade = request.headers.get("Upgrade");
      if (!upgrade || upgrade.toLowerCase() !== "websocket") {
        return new Response(
          "MyRemote Signaling Server is running. Connect via WebSocket on /peerjs.",
          { status: 200, headers: { "content-type": "text/plain; charset=utf-8" } }
        );
      }

      const stub = env.SIGNALING_ROOM.get(env.SIGNALING_ROOM.idFromName(ROOM_NAME));
      return stub.fetch(request);
    }

    return new Response("Not Found", { status: 404 });
  }
};

export class SignalingRoom extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this._core = new SignalingCore();
    this._restored = false;

    // Handle MyRemote's 20 s {"type":"HEARTBEAT"} JSON message at the edge without waking this DO from hibernation.
    this.ctx.setWebSocketAutoResponse(
      new WebSocketRequestResponsePair('{"type":"HEARTBEAT"}', '{"type":"HEARTBEAT-ACK"}')
    );
  }

  _ensureRestored() {
    if (this._restored) return;
    this._restored = true;
    const entries = [];
    for (const ws of this.ctx.getWebSockets()) {
      const meta = ws.deserializeAttachment();
      if (meta && meta.id && meta.token) {
        entries.push({ socket: ws, id: meta.id, token: meta.token });
      }
    }
    this._core.restore(entries);
  }

  async fetch(request) {
    this._ensureRestored();
    const url = new URL(request.url);

    if (url.pathname === "/health") {
      return Response.json({
        status: "ok",
        service: "myremote-signaling",
        peersOnline: this._core.peerCount
      });
    }

    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") {
      return new Response("Expected WebSocket upgrade", { status: 426 });
    }

    const id = url.searchParams.get("id") ?? "";
    const token = url.searchParams.get("token") ?? "";

    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);

    this.ctx.acceptWebSocket(server);
    const result = this._core.register(server, id, token);

    if (!result.ok) {
      server.send(JSON.stringify({
        type: result.errorType,
        payload: { msg: result.message }
      }));
      server.close(1008, result.message);
      return new Response(null, { status: 101, webSocket: client });
    }

    server.serializeAttachment({ id, token });
    server.send(JSON.stringify({ type: "OPEN" }));
    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(ws, message) {
    this._ensureRestored();
    const rawText = typeof message === "string"
      ? message
      : new TextDecoder().decode(message);

    const deliveries = this._core.handleMessage(ws, rawText);
    for (const item of deliveries) {
      try {
        item.targetSocket.send(item.text);
      } catch {
        this._core.unregister(item.targetSocket);
      }
    }
  }

  async webSocketClose(ws) {
    this._ensureRestored();
    this._core.unregister(ws);
  }

  async webSocketError(ws) {
    this._ensureRestored();
    this._core.unregister(ws);
    try {
      ws.close(1011, "Socket error");
    } catch {
      // Ignore already-closed sockets.
    }
  }
}
