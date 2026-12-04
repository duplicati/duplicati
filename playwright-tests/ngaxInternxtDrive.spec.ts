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
    data.Backup.Name = "Internxt backup";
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
  return new URL(saved.backup.TargetURL.replace(/^internxt:/, "http:"));
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
});

// The new UI lists Internxt Drive with the other cloud services and asks only for the
// folder and the account (issue #6349)
test("ngax lists Internxt Drive with the proprietary destinations", async ({ page }) => {
  await editDestination(page, "file://C:\\backups");

  const option = page.locator("#type optgroup", { has: page.locator("option", { hasText: "Internxt Drive" }) });
  await expect(option).toHaveAttribute("label", "Proprietary");
});

test("ngax builds the Internxt Drive url from the folder and the account", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");

  await page.selectOption("#type", { label: "Internxt Drive" });
  // Internxt Drive has no server to choose
  await expect(page.locator("#generic_server")).toHaveCount(0);
  await page.fill("#generic_path", "/Backups/laptop/");
  await page.fill("#generic_username", "jane@example.com");
  await page.fill("#generic_password", "secret");

  const url = await save(page, saved);
  expect(saved.backup.TargetURL).toMatch(/^internxt:\/\/Backups\/laptop\?/);
  expect(url.searchParams.get("auth-username")).toBe("jane@example.com");
  expect(url.searchParams.get("auth-password")).toBe("secret");
});

test("ngax opens an Internxt Drive url in the Internxt Drive form and keeps it", async ({ page }) => {
  const stored = "internxt://Backups/laptop?auth-username=jane&auth-password=secret";
  const saved = await editDestination(page, stored);

  await expect(page.locator("#type")).toHaveValue("internxt");
  await expect(page.locator("#generic_server")).toHaveCount(0);
  await expect(page.locator("#generic_path")).toHaveValue("Backups/laptop");
  await expect(page.locator("#generic_username")).toHaveValue("jane");

  await save(page, saved);
  expect(saved.backup.TargetURL).toBe(stored);
});
