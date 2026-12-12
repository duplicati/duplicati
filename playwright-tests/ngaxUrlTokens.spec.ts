import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

async function login(page: Page) {
  // Stop at an empty page after the login, so ngax keeps the token it gets
  const rootUrl = `${SERVER_URL}/`;
  await page.route(rootUrl, (route) =>
    route.fulfill({ contentType: "text/html", body: "<html></html>" }),
  );
  await page.goto(LOGIN_URL);
  await page.fill("#login-password", WEBSERVICE_PASSWORD);
  await page.click("#login-button");
  await page.waitForURL(rootUrl);
  await page.unroute(rootUrl);
}

// The address of a request ends up in logs and the browser history, so the token is
// sent as the first message on the websocket and not in its address
test("ngax sends the websocket token as a message", async ({ page }) => {
  await login(page);

  const sockets: { url: URL; sent: string[]; received: string[] }[] = [];
  page.on("websocket", (ws) => {
    const socket = { url: new URL(ws.url()), sent: [] as string[], received: [] as string[] };
    sockets.push(socket);
    ws.on("framesent", (frame) => socket.sent.push(String(frame.payload)));
    ws.on("framereceived", (frame) => socket.received.push(String(frame.payload)));
  });

  await page.goto(NGAX_URL);

  // The server answers the token, and then sends its state
  await expect
    .poll(() => sockets[0]?.received.some((x) => "LastEventID" in JSON.parse(x)), { timeout: 20000 })
    .toBe(true);

  expect(sockets[0].url.pathname).toBe("/notifications");
  expect(sockets[0].url.search).toBe("");
  const first = JSON.parse(sockets[0].sent[0]);
  expect(first.Version).toBe(1);
  expect(first.Token.length).toBeGreaterThan(20);
  expect(JSON.parse(sockets[0].received[0])).toMatchObject({ Type: "auth", Success: true });

  // The state is used, and the answer to the token is not mistaken for it
  await expect
    .poll(() =>
      page.evaluate(() =>
        (window as any).angular.element(document.body).injector().get("ServerStatus").state.connectionState,
      ),
    )
    .toBe("connected");
});

// The passphrase of an exported configuration is sent in the body of the request
test("ngax exports a configuration without the passphrase in an address", async ({ page }) => {
  await login(page);

  const urls: string[] = [];
  page.on("request", (request) => urls.push(request.url()));

  let exported: { method: string; url: URL; body: any } | null = null;
  await page.route("**/api/v1/backup/1/export**", async (route) => {
    exported = {
      method: route.request().method(),
      url: new URL(route.request().url()),
      body: route.request().postDataJSON(),
    };
    await route.fulfill({
      contentType: "application/octet-stream",
      headers: {
        "Content-Disposition": "attachment; filename=My%20backup-duplicati-config.json.aes",
        "Access-Control-Expose-Headers": "Content-Disposition",
      },
      body: "AES-stand-in",
    });
  });

  await page.goto(`${NGAX_URL}#/export/1`);
  await page.waitForLoadState("networkidle");
  await page.check("#type-file");
  await page.check("#use-encryption");
  await page.fill("#encryption-passphrase", "export secret&+");
  await page.fill("#confirm-encryption-passphrase", "export secret&+");

  const downloadPromise = page.waitForEvent("download");
  await page.locator('a[ng-click="doExport()"]').click();
  const download = await downloadPromise;

  expect(download.suggestedFilename()).toBe("My backup-duplicati-config.json.aes");
  expect(exported!.method).toBe("POST");
  expect(exported!.url.search).toBe("");
  expect(exported!.body).toEqual({ ExportPasswords: true, Passphrase: "export secret&+" });
  expect(urls.filter((x) => x.includes("passphrase") || x.includes("secret"))).toEqual([]);
});
