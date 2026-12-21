import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

// The tray icon finds the tab in use by this invisible character at the end of the title (issue #2653)
const TITLE_MARK = "\u2063";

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

async function openNgax(page: Page) {
  await page.goto(NGAX_URL);
  await expect(page.locator("#connection-lost-dialog")).toBeHidden();
  await expect(page).toHaveTitle(/ - Duplicati\u2063$/);
}

test("ngax tells an older tab that it was opened again in another tab", async ({ context }) => {
  const first = await context.newPage();
  await login(first);
  await openNgax(first);
  await expect(first.locator("#open-elsewhere-dialog")).toBeHidden();

  // Opening the page again, as the tray icon does, makes the new tab the one in use
  const second = await context.newPage();
  await openNgax(second);

  await expect(first.locator("#open-elsewhere-dialog")).toBeVisible();
  await expect(first.locator("#open-elsewhere-dialog")).toContainText("opened again in another tab");
  await expect(first).toHaveTitle(/ - Duplicati$/);
  await expect(second.locator("#open-elsewhere-dialog")).toBeHidden();
  expect(await second.title()).toMatch(new RegExp(`${TITLE_MARK}$`));

  // The older tab can be taken back
  await first.locator("#open-elsewhere-dialog a.button", { hasText: "Use here" }).click();
  await expect(first.locator("#open-elsewhere-dialog")).toBeHidden();
  await expect(first).toHaveTitle(/ - Duplicati\u2063$/);
  await expect(second.locator("#open-elsewhere-dialog")).toBeVisible();
  await expect(second).toHaveTitle(/ - Duplicati$/);
});
