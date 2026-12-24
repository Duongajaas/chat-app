import { describe, expect, it, vi } from "vitest";
import { MAX_AVATAR_BYTES, prepareAvatar, resolveAvatarUrl } from "../src/utils/avatars";

describe("avatar URLs", () => {
  it("uses the API origin for local avatar images when Vite runs on another port", () => {
    const path = "/api/users/user-id/avatar?v=version";
    expect(resolveAvatarUrl(path, "http://localhost:5000/api")).toBe(`http://localhost:5000${path}`);
    expect(resolveAvatarUrl(path, "/api")).toBe(path);
    expect(resolveAvatarUrl(path, "https://example.test/chat/api/")).toBe(`https://example.test/chat${path}`);
    expect(resolveAvatarUrl("https://images.test/avatar.png", "/api")).toBe("https://images.test/avatar.png");
    expect(resolveAvatarUrl("blob:preview", "/api")).toBe("blob:preview");
  });
});

describe("avatar file validation", () => {
  it.each([
    { type: "image/svg+xml", size: 20 },
    { type: "image/png", size: 0 },
    { type: "image/jpeg", size: MAX_AVATAR_BYTES + 1 },
  ])("rejects invalid files before decoding: %o", async file => {
    await expect(prepareAvatar(file as File)).rejects.toThrow("tối đa 5 MB");
  });

  it("reports a corrupt image without starting an upload", async () => {
    vi.stubGlobal("createImageBitmap", vi.fn().mockRejectedValue(new Error("decode error")));
    try {
      await expect(prepareAvatar({ type: "image/png", size: 20 } as File)).rejects.toThrow("Không đọc được ảnh");
    } finally {
      vi.unstubAllGlobals();
    }
  });
});
