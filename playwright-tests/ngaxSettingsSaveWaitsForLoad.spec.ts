import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

test.use({ locale: "en-US" });

async function login(page: Page) {
  // After a successful login the page continues to the new UI, which refreshes the
  // login token while it loads. Leaving it halfway can leave ngax with a token the
  // server already replaced, so stop at an empty page instead.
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

// Holds back one answer from the server until the test lets it through
async function holdBack(page: Page, url: RegExp) {
  let release = () => {};
  const released = new Promise<void>((resolve) => (release = resolve));
  await page.route(url, async (route) => {
    if (route.request().method() === "GET") await released;
    await route.fallback();
  });
  return release;
}

test("ngax settings cannot be saved before the server settings have arrived", async ({ page }) => {
  await login(page);
  const releaseSettings = await holdBack(page, /\/api\/v1\/serversettings$/);

  const patches: string[] = [];
  page.on("request", (r) => {
    if (r.url().endsWith("/api/v1/serversettings") && r.method() === "PATCH") patches.push(r.postData() ?? "");
  });

  await page.goto(`${NGAX_URL}#/settings`);
  const save = page.locator("#save");
  await expect(save).toBeVisible();
  await expect(save).toBeDisabled();

  releaseSettings();
  await expect(save).toBeEnabled();
  expect(patches).toEqual([]);
});

test("ngax settings cannot be saved before the system info has arrived", async ({ page }) => {
  await login(page);
  const releaseSystemInfo = await holdBack(page, /\/api\/v1\/systeminfo$/);

  await page.goto(`${NGAX_URL}#/settings`);
  const save = page.locator("#save");
  await expect(save).toBeVisible();
  await expect(save).toBeDisabled();

  releaseSystemInfo();
  await expect(save).toBeEnabled();
});
