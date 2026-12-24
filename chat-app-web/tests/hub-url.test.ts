import { describe, expect, it } from "vitest";
import { resolveHubUrl } from "../src/utils/hubUrl";

describe("SignalR endpoint", () => {
  it.each([
    ["http://localhost:5000/api", "http://localhost:5000/hubs/chat"],
    ["http://localhost:5000/api/", "http://localhost:5000/hubs/chat"],
    ["http://localhost:5000", "http://localhost:5000/hubs/chat"],
    ["/api", "/hubs/chat"],
    ["/backend/api", "/backend/hubs/chat"],
    ["https://example.test/backend/api", "https://example.test/backend/hubs/chat"],
  ])("derives the hub from API base %s", (api, hub) => {
    expect(resolveHubUrl(api)).toBe(hub);
    expect(resolveHubUrl(api, "  ")).toBe(hub);
  });

  it("preserves an explicitly configured realtime endpoint", () => {
    expect(resolveHubUrl("http://localhost:5000/api", " https://realtime.test/chat ")).toBe("https://realtime.test/chat");
  });
});
