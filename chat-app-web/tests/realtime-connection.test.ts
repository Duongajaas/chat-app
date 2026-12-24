import { afterEach, beforeEach, expect, it, vi } from "vitest";

interface FakeHub {
  state: string;
  url: string;
  handlers: Map<string, (payload: unknown) => void>;
  start: ReturnType<typeof vi.fn>;
  stop: ReturnType<typeof vi.fn>;
  invoke: ReturnType<typeof vi.fn>;
  reconnecting?: () => void;
  reconnected?: () => Promise<void>;
  closed?: () => void;
}
const mocks = vi.hoisted(() => ({ hubs: [] as FakeHub[], failedStarts: 0, session: 0,
  conversations: vi.fn(), getById: vi.fn(), reconcile: undefined as undefined | (() => Promise<void>) }));
vi.mock("../src/api/client", () => ({ BASE_URL: "http://localhost:5000/api", getSessionVersion: () => mocks.session, getValidAccessToken: vi.fn() }));
vi.mock("../src/api/messages", () => ({ messagesApi: {} }));
vi.mock("../src/api/conversations", () => ({ conversationsApi: { list: mocks.conversations, getById: mocks.getById } }));
vi.mock("../src/realtime/reconciliation", () => ({ startReconciliation: (callback: () => Promise<void>) => {
  mocks.reconcile = callback;
  return () => { mocks.reconcile = undefined; };
} }));
vi.mock("@microsoft/signalr", () => ({
  HubConnectionState: { Connected: "Connected", Disconnected: "Disconnected", Reconnecting: "Reconnecting" },
  HubConnectionBuilder: class {
    url = "";
    withUrl(url: string) { this.url = url; return this; }
    withAutomaticReconnect() { return this; }
    build() {
      const hub: FakeHub = {
        url: this.url, state: "Disconnected", handlers: new Map(),
        start: vi.fn(async () => {
          if (mocks.failedStarts-- > 0) throw new Error("network unavailable");
          hub.state = "Connected";
        }),
        stop: vi.fn(async () => { hub.state = "Disconnected"; hub.closed?.(); }),
        invoke: vi.fn(async (method: string) => {
          if (method === "RefreshPresence") hub.handlers.get("PresenceSnapshot")?.(["peer"]);
        }),
      };
      const result = Object.assign(hub, {
        on: (name: string, callback: (payload: unknown) => void) => hub.handlers.set(name, callback),
        onreconnecting: (callback: () => void) => { hub.reconnecting = callback; },
        onreconnected: (callback: () => Promise<void>) => { hub.reconnected = callback; },
        onclose: (callback: () => void) => { hub.closed = callback; },
      });
      mocks.hubs.push(hub);
      return result;
    }
  },
}));

import { startChatHub, stopChatHub } from "../src/realtime/connection";
import { useChatStore } from "../src/store/chatStore";
import { usePresenceStore } from "../src/store/presenceStore";

beforeEach(async () => {
  await stopChatHub();
  vi.useFakeTimers();
  vi.clearAllMocks();
  vi.stubGlobal("window", { dispatchEvent: vi.fn() });
  mocks.hubs.length = 0; mocks.failedStarts = 0; mocks.session = 0;
  mocks.conversations.mockResolvedValue({ items: [], nextCursor: null });
  useChatStore.getState().reset();
  usePresenceStore.getState().reset();
});
afterEach(async () => {
  await stopChatHub();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

it("connects to the API server and receives presence without a page reload", async () => {
  startChatHub("alice");
  await vi.advanceTimersByTimeAsync(0);
  expect(mocks.hubs[0].url).toBe("http://localhost:5000/hubs/chat");
  expect(useChatStore.getState().connectionStatus).toBe("connected");
  expect(usePresenceStore.getState().onlineUserIds.has("peer")).toBe(true);
});

it("retries a failed initial connection and restores the connected state", async () => {
  mocks.failedStarts = 1;
  startChatHub("alice");
  await vi.advanceTimersByTimeAsync(0);
  expect(useChatStore.getState().connectionStatus).toBe("disconnected");
  await vi.advanceTimersByTimeAsync(1000);
  expect(mocks.hubs[0].start).toHaveBeenCalledTimes(2);
  expect(useChatStore.getState().connectionStatus).toBe("connected");
  expect(usePresenceStore.getState().onlineUserIds.has("peer")).toBe(true);
});

it("keeps realtime connected when a history refresh fails and still receives new messages", async () => {
  mocks.conversations.mockRejectedValue(new Error("REST temporarily unavailable"));
  startChatHub("alice");
  await vi.advanceTimersByTimeAsync(1000);
  expect(useChatStore.getState().connectionStatus).toBe("connected");
  expect(mocks.hubs[0].start).toHaveBeenCalledTimes(1);
  mocks.hubs[0].handlers.get("ReceiveMessage")?.({ id: "new-message", conversationId: "room", senderId: "peer", sequence: 1,
    content: "Live message", createdAt: "2026-11-18T01:00:00Z" });
  expect(useChatStore.getState().messagesByConversation.room[0].content).toBe("Live message");
});

it("clears stale presence during reconnect and resynchronizes it even if REST fails", async () => {
  startChatHub("alice");
  await vi.advanceTimersByTimeAsync(0);
  const hub = mocks.hubs[0];
  hub.state = "Reconnecting";
  hub.reconnecting?.();
  expect(useChatStore.getState().connectionStatus).toBe("connecting");
  expect(usePresenceStore.getState().onlineUserIds.size).toBe(0);
  mocks.conversations.mockRejectedValue(new Error("REST temporarily unavailable"));
  hub.state = "Connected";
  await hub.reconnected?.();
  expect(useChatStore.getState().connectionStatus).toBe("connected");
  expect(usePresenceStore.getState().onlineUserIds.has("peer")).toBe(true);
  await expect(mocks.reconcile?.()).rejects.toThrow("REST temporarily unavailable");
  expect(hub.invoke).toHaveBeenCalledWith("RefreshPresence");
});

it("clears presence on stop and ignores late events from the previous account", async () => {
  startChatHub("alice");
  await vi.advanceTimersByTimeAsync(0);
  const old = mocks.hubs[0];
  await stopChatHub();
  expect(useChatStore.getState().connectionStatus).toBe("disconnected");
  expect(usePresenceStore.getState().onlineUserIds.size).toBe(0);
  mocks.session++;
  startChatHub("bob");
  await vi.advanceTimersByTimeAsync(0);
  old.handlers.get("PresenceSnapshot")?.(["old-account-contact"]);
  expect(usePresenceStore.getState().onlineUserIds.has("old-account-contact")).toBe(false);
});
