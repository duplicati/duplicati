import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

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

// Opens backup 42 with the given destination in the editor, and returns the
// backup that the editor saves
async function editDestination(page: Page, targetUrl: string) {
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    const response = await route.fetch({
      url: route.request().url().replace("/backup/42", "/backupdefaults"),
    });
    const data = await response.json();
    data.Backup.ID = "42";
    data.Backup.Name = "Yandex Disk backup";
    data.Backup.TargetURL = targetUrl;
    data.Backup.Sources = ["%HOME%"];
    data.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
    await route.fulfill({ response, json: data });
  });

  const saved: { backup: any } = { backup: null };
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "PUT") return route.fallback();
    saved.backup = route.request().postDataJSON().Backup;
    await route.fulfill({ json: {} });
  });

  await page.goto(`${NGAX_URL}#/edit/42`);
  await page.waitForLoadState("networkidle");
  await page.click("button.step2");
  return saved;
}

async function save(page: Page, saved: { backup: any }) {
  await page.click("button.step5");
  await page.click("#save");
  await expect.poll(() => saved.backup, { timeout: 15000 }).not.toBeNull();
  return new URL(saved.backup.TargetURL.replace(/^webdav:/, "http:"));
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
});

// Yandex Disk serves WebDAV on webdav.yandex.ru over SSL (issue #1918)
test("ngax builds the Yandex Disk url from the username and the folder", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");

  await page.selectOption("#type", { label: "Yandex Disk" });
  await page.fill("#yandex-username", "jane@yandex.ru");
  await page.fill("#yandex-password", "app-password");
  await page.fill("#yandex-path", "/Backups/laptop");

  const url = await save(page, saved);
  expect(saved.backup.TargetURL).toMatch(/^webdav:\/\/webdav\.yandex\.ru\/Backups\/laptop\?/);
  expect(url.searchParams.get("auth-username")).toBe("jane@yandex.ru");
  expect(url.searchParams.get("auth-password")).toBe("app-password");
  expect(url.searchParams.get("use-ssl")).toBe("true");
});

test("ngax opens a Yandex Disk WebDAV url in the Yandex Disk form", async ({ page }) => {
  // Also a url on the .com host, in another case, and over webdavs
  for (const [stored, expected] of [
    [
      "webdav://webdav.yandex.ru/Backups?auth-username=jane&auth-password=secret&use-ssl=true",
      "webdav://webdav.yandex.ru/Backups?auth-username=jane&auth-password=secret&use-ssl=true",
    ],
    [
      "webdavs://WebDAV.Yandex.COM/Backups?auth-username=jane&auth-password=secret",
      "webdav://webdav.yandex.ru/Backups?auth-username=jane&auth-password=secret&use-ssl=true",
    ],
  ]) {
    await page.unrouteAll();
    const saved = await editDestination(page, stored);

    await expect(page.locator("#type")).toHaveValue("yandex");
    await expect(page.locator("#yandex-username")).toHaveValue("jane");
    await expect(page.locator("#yandex-path")).toHaveValue("Backups");

    await save(page, saved);
    expect(saved.backup.TargetURL).toBe(expected);
  }
});

test("ngax keeps other WebDAV urls out of the Yandex Disk form", async ({ page }) => {
  const stored = "webdav://webdav.yandex.ru.example.com/backups?auth-username=jane&auth-password=secret";
  const saved = await editDestination(page, stored);

  await expect(page.locator("#type")).toHaveValue("webdav");
  await expect(page.locator("#generic-server")).toBeVisible();

  await save(page, saved);
  expect(saved.backup.TargetURL).toBe(stored);
});
