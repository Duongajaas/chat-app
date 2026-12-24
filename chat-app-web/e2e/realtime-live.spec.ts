import { test, expect, type Page } from "@playwright/test";

const api = (process.env.CHATAPP_E2E_API_URL || "").replace(/\/$/, "");
test.skip(!api, "Requires an isolated backend configured with CHATAPP_E2E_API_URL.");

test("two accounts receive live messages and online/offline changes without reloading", async ({ browser, request }) => {
  test.setTimeout(60000);
  const suffix = Date.now().toString(36);
  const password = "RealtimeTest123!";
  const accounts: { username: string; id: string; token: string }[] = [];
  for (const name of ["Alice", "Bob"]) {
    const username = `rt_${name.toLowerCase()}_${suffix}`;
    const response = await request.post(`${api}/auth/register`, {
      headers: { Origin: "http://localhost:4173" },
      data: { username, email: `${username}@example.test`, password, fullName: `Realtime ${name}` },
    });
    expect(response.ok()).toBe(true);
    const auth = await response.json();
    accounts.push({ username, id: auth.user.id, token: auth.accessToken });
  }
  const [alice, bob] = accounts;
  const invitation = await request.post(`${api}/friend-requests`, {
    headers: { Authorization: `Bearer ${alice.token}` }, data: { receiverId: bob.id },
  });
  expect(invitation.ok()).toBe(true);
  const invitationId = (await invitation.json()).id;
  expect((await request.put(`${api}/friend-requests/${invitationId}/accept`, {
    headers: { Authorization: `Bearer ${bob.token}` },
  })).ok()).toBe(true);
  expect((await request.post(`${api}/conversations/direct`, {
    headers: { Authorization: `Bearer ${alice.token}` }, data: { otherUserId: bob.id },
  })).ok()).toBe(true);

  const contexts = [await browser.newContext(), await browser.newContext()];
  async function login(page: Page, username: string, peer: string) {
    await page.goto("/login");
    await page.getByLabel("Username", { exact: true }).fill(username);
    await page.getByLabel("Mật khẩu", { exact: true }).fill(password);
    await page.getByRole("button", { name: "Đăng nhập", exact: true }).click();
    await page.locator(".conversation-item").filter({ hasText: peer }).click();
    await expect(page.getByPlaceholder(`Nhắn tin tới ${peer}`)).toBeVisible();
  }
  function frames(page: Page) {
    const received: string[] = [];
    page.on("websocket", socket => socket.on("framereceived", frame => {
      if (typeof frame.payload === "string") received.push(frame.payload);
    }));
    return received;
  }
  try {
    const a = await contexts[0].newPage();
    const b = await contexts[1].newPage();
    const receivedA = frames(a);
    const receivedB = frames(b);
    await login(a, alice.username, "Realtime Bob");
    await login(b, bob.username, "Realtime Alice");
    await expect(a.locator(".chat-window__status")).toHaveText("Đang hoạt động", { timeout: 10000 });
    await expect(b.locator(".chat-window__status")).toHaveText("Đang hoạt động");
    await expect(a.getByText("Đang kết nối lại…", { exact: true })).toHaveCount(0);

    const fromAlice = `live from alice ${suffix}`;
    await a.getByPlaceholder("Nhắn tin tới Realtime Bob").fill(fromAlice);
    await a.getByPlaceholder("Nhắn tin tới Realtime Bob").press("Enter");
    await expect.poll(() => receivedB.some(frame => frame.includes(fromAlice)), { timeout: 8000 }).toBe(true);
    await expect(b.locator(".message-bubble").filter({ hasText: fromAlice })).toHaveCount(1);

    const fromBob = `live from bob ${suffix}`;
    await b.getByPlaceholder("Nhắn tin tới Realtime Alice").fill(fromBob);
    await b.getByPlaceholder("Nhắn tin tới Realtime Alice").press("Enter");
    await expect.poll(() => receivedA.some(frame => frame.includes(fromBob)), { timeout: 8000 }).toBe(true);
    await expect(a.locator(".message-bubble").filter({ hasText: fromBob })).toHaveCount(1);

    await contexts[1].close();
    await expect(a.locator(".chat-window__status")).toHaveText("Không hoạt động", { timeout: 10000 });
    const returning = await browser.newContext();
    contexts.push(returning);
    const back = await returning.newPage();
    await login(back, bob.username, "Realtime Alice");
    await expect(a.locator(".chat-window__status")).toHaveText("Đang hoạt động", { timeout: 10000 });
    await expect(back.locator(".message-bubble").filter({ hasText: fromAlice })).toHaveCount(1);
  } finally {
    await Promise.all(contexts.map(context => context.close()));
  }
});
