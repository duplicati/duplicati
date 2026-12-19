import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

// The server setting that pauses the server while the connection is metered (issue #5482)
const SETTING = "pause-on-metered-connection";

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

// Reads a server setting through the page's own AppService, which holds the login token
function readSetting(page: Page, key: string) {
  return page.evaluate(
    (key) =>
      new Promise<string | null>((resolve, reject) => {
        const appService = (window as any).angular
          .element(document.body)
          .injector()
          .get("AppService");
        appService.get("/serversettings").then(
          (response: any) => resolve(response.data[key] ?? null),
          (error: any) => reject(new Error(`get /serversettings: ${error.status}`)),
        );
      }),
    key,
  );
}

// Waits until the settings page has filled in the server settings and knows the system info.
// The checkbox is shown before that, and a save would then send the empty form, so the
// settings that arrive later put the checkbox back to its old value
async function waitForSettings(page: Page) {
  await page.waitForFunction(() => {
    const checkbox = document.querySelector("#pauseOnMeteredConnection");
    const scope = checkbox && (window as any).angular.element(checkbox).scope();
    return scope?.advancedOptions !== undefined && scope?.SystemInfo?.BrowserLocale !== undefined;
  });
}

async function saveSettings(page: Page) {
  const saved = page.waitForResponse(
    (r) => r.url().endsWith("/api/v1/serversettings") && r.request().method() === "PATCH",
  );
  await page.click("#save");
  expect((await saved).ok()).toBe(true);
}

test("ngax settings switch the pause on metered connections on and off", async ({ page }) => {
  await login(page);
  await page.goto(`${NGAX_URL}#/settings`);
  await waitForSettings(page);

  const checkbox = page.locator("#pauseOnMeteredConnection");
  await expect(checkbox).not.toBeChecked();
  await expect(page.locator(".sublabel", { hasText: "When the connection becomes metered" })).toBeVisible();

  try {
    await checkbox.check();
    await saveSettings(page);
    expect((await readSetting(page, SETTING))?.toLowerCase()).toBe("true");

    // The page is already at the settings, so going there again would not load them again
    await page.reload();
    await waitForSettings(page);
    await expect(checkbox).toBeChecked();

    await checkbox.uncheck();
    await saveSettings(page);
    expect((await readSetting(page, SETTING))?.toLowerCase()).toBe("false");
  } finally {
    // Leave the server as the other tests expect it
    await page.evaluate(
      (key) =>
        (window as any).angular
          .element(document.body)
          .injector()
          .get("AppService")
          .patch("/serversettings", { [key]: false }),
      SETTING,
    );
  }
});
