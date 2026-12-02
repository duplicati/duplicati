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
    data.Backup.Name = "Nextcloud backup";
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

// Nextcloud and ownCloud keep the files of a user under remote.php/dav/files/<user>,
// which users had to find themselves (issues #616 and #4628)
test("ngax builds the Nextcloud path from the username and the folder", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");

  await page.selectOption("#type", { label: "Nextcloud / ownCloud" });
  await expect(page.locator("#nextcloud_ssl")).toBeChecked();
  await page.fill("#nextcloud_server", "cloud.example.com");
  await page.fill("#nextcloud_username", "jane@example.com");
  await page.fill("#nextcloud_password", "app-password");
  await page.fill("#nextcloud_path", "Backups/laptop");

  const url = await save(page, saved);
  expect(saved.backup.TargetURL).toMatch(/^webdav:\/\/cloud\.example\.com\/remote\.php\/dav\/files\/jane%40example\.com\/Backups\/laptop\?/);
  expect(url.searchParams.get("auth-username")).toBe("jane@example.com");
  expect(url.searchParams.get("auth-password")).toBe("app-password");
  expect(url.searchParams.get("use-ssl")).toBe("true");
});

test("ngax opens a Nextcloud WebDAV url in the Nextcloud form and keeps it", async ({ page }) => {
  const stored =
    "webdav://cloud.example.com:8443/remote.php/dav/files/jane/Backups/laptop?auth-username=jane&auth-password=secret&use-ssl=true";
  const saved = await editDestination(page, stored);

  await expect(page.locator("#type")).toHaveValue("nextcloud");
  await expect(page.locator("#nextcloud_server")).toHaveValue("cloud.example.com");
  await expect(page.locator("#nextcloud_port")).toHaveValue("8443");
  await expect(page.locator("#nextcloud_username")).toHaveValue("jane");
  await expect(page.locator("#nextcloud_path")).toHaveValue("Backups/laptop");
  await expect(page.locator("#nextcloud_ssl")).toBeChecked();

  await save(page, saved);
  expect(saved.backup.TargetURL).toBe(stored);
});

test("ngax keeps other WebDAV urls in the WebDAV form", async ({ page }) => {
  // A plain WebDAV server, and a Nextcloud path of another user than the one that signs in
  for (const stored of [
    "webdav://dav.example.com/backups?auth-username=jane&auth-password=secret",
    "webdav://cloud.example.com/remote.php/dav/files/admin/shared?auth-username=jane&auth-password=secret",
  ]) {
    await page.unrouteAll();
    const saved = await editDestination(page, stored);

    await expect(page.locator("#type")).toHaveValue("webdav");
    await expect(page.locator("#generic_server")).toBeVisible();

    await save(page, saved);
    expect(saved.backup.TargetURL).toBe(stored);
  }
});
