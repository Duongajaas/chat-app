import { test, expect, type Page } from "@playwright/test";

async function mockProfile(page: Page) {
  const png = (await picture(page)).buffer;
  const user = { id: "avatar-user", username: "avatar", fullName: "Avatar User", email: "avatar@example.test", bio: "Giới thiệu", isVerified: true, avatarUrl: "/api/users/avatar-user/avatar?v=old" };
  const token = `header.${Buffer.from(JSON.stringify({ exp: 4102444800 })).toString("base64url")}.signature`;
  const uploads: Buffer[] = [];
  const state = { failUpload: false, uploads, user };
  await page.route("**/hubs/**", route => route.fulfill({ status: 503, body: "offline" }));
  await page.route("https://accounts.google.com/**", route => route.abort());
  await page.route(url => url.pathname.startsWith("/api/"), async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === "/api/auth/refresh-token") return route.fulfill({ json: { accessToken: token } });
    if (path === "/api/users/me") return route.fulfill({ json: user });
    if (path === "/api/users/me/avatar") {
      uploads.push(request.postDataBuffer()!);
      if (state.failUpload) return route.fulfill({ status: 503, json: { message: "Không thể lưu ảnh. Thử lại." } });
      user.avatarUrl = "/api/users/avatar-user/avatar?v=new";
      return route.fulfill({ json: user });
    }
    if (path === "/api/users/avatar-user/avatar") return route.fulfill({ contentType: "image/png", body: png });
    if (path === "/api/conversations") return route.fulfill({ json: { items: [], nextCursor: null } });
    return route.fulfill({ json: [] });
  });
  await page.goto("/profile");
  await expect(page.getByRole("button", { name: "Đổi ảnh đại diện" })).toBeVisible();
  return state;
}

async function picture(page: Page) {
  const base64 = await page.evaluate(() => {
    const canvas = document.createElement("canvas");
    canvas.width = 800; canvas.height = 600;
    const context = canvas.getContext("2d")!;
    context.fillStyle = "#33d6a6";
    context.fillRect(0, 0, 800, 600);
    return canvas.toDataURL("image/png").split(",")[1];
  });
  return { name: "photo.png", mimeType: "image/png", buffer: Buffer.from(base64, "base64") };
}

test("personal avatar is uploaded, appears in navigation, and persists after reloading", async ({ page }) => {
  const state = await mockProfile(page);
  await page.locator('input[type="file"]').setInputFiles(await picture(page));
  await expect(page.getByRole("status")).toHaveText("Đã đổi ảnh đại diện.");
  expect(state.uploads).toHaveLength(1);
  expect(state.uploads[0].toString("latin1")).toContain("image/webp");
  await expect(page.locator(".profile-avatar img")).toHaveAttribute("src", state.user.avatarUrl);
  await page.reload();
  await expect(page.locator(".profile-avatar img")).toHaveAttribute("src", state.user.avatarUrl);
  await page.getByRole("link", { name: "Quay lại trò chuyện" }).click();
  await expect(page.locator(".sidebar-avatar-btn img")).toHaveAttribute("src", state.user.avatarUrl);
});

test("unsupported and corrupt files keep the current avatar and are not uploaded", async ({ page }) => {
  const state = await mockProfile(page);
  const original = state.user.avatarUrl;
  await page.locator('input[type="file"]').setInputFiles({ name: "unsafe.svg", mimeType: "image/svg+xml", buffer: Buffer.from("<svg></svg>") });
  await expect(page.getByRole("alert")).toContainText("tối đa 5 MB");
  await page.locator('input[type="file"]').setInputFiles({ name: "broken.png", mimeType: "image/png", buffer: Buffer.from("not an image") });
  await expect(page.getByRole("alert")).toContainText("Không đọc được ảnh");
  expect(state.uploads).toHaveLength(0);
  await expect(page.locator(".profile-avatar img")).toHaveAttribute("src", original);
});

test("a failed upload preserves the old avatar and allows retrying the same file on mobile", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const state = await mockProfile(page);
  const file = await picture(page);
  state.failUpload = true;
  await page.locator('input[type="file"]').setInputFiles(file);
  await expect(page.getByRole("alert")).toHaveText("Không thể lưu ảnh. Thử lại.");
  await expect(page.locator(".profile-avatar img")).toHaveAttribute("src", "/api/users/avatar-user/avatar?v=old");
  state.failUpload = false;
  await page.locator('input[type="file"]').setInputFiles(file);
  await expect(page.getByRole("status")).toHaveText("Đã đổi ảnh đại diện.");
  await expect(page.locator(".profile-avatar img")).toHaveAttribute("src", state.user.avatarUrl);
  expect(state.uploads).toHaveLength(2);
});
