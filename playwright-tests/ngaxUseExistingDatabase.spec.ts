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

const EXISTING_DB = "/data/existing-cli-database.sqlite";

// Saves a new backup in ngax, where the server reports that the command line already has a
// local database for the destination, answers the question with the given button and
// returns the request that creates the backup.
async function saveAnswering(page: Page, answer: "Yes" | "No") {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);

  await page.route("**/api/v1/remoteoperation/dbpath", (route) =>
    route.fulfill({ json: { Exists: true, Path: EXISTING_DB } }),
  );

  let created: { url: URL; body: any } | null = null;
  await page.route("**/api/v1/backups**", async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    created = { url: new URL(route.request().url()), body: route.request().postDataJSON() };
    await route.fulfill({ json: { ID: "1", Temporary: false } });
  });

  // A filled in new backup with a local folder destination, so no step needs to be typed in
  await page.route("**/api/v1/backupdefaults", async (route) => {
    const response = await route.fetch();
    const data = await response.json();
    data.Backup.Name = "Existing database";
    data.Backup.TargetURL = "file:///tmp/duplicati-existing-db-test";
    data.Backup.Sources = ["%HOME%"];
    await route.fulfill({ response, json: data });
  });

  await page.goto(`${NGAX_URL}#/add`);
  await page.waitForLoadState("networkidle");
  await page.locator("#encryption").selectOption({ label: "No encryption" });
  await page.click("#steps-legend__5");
  await page.click("#save");

  await page.getByRole("link", { name: answer, exact: true }).click();

  await expect.poll(() => created, { timeout: 15000 }).not.toBeNull();
  return created!;
}

// The server keeps the local database only when the request asks for it with
// existingdb=true, as the new UI does; the database path in the body alone is not used.
test("ngax keeps the existing local database when the answer is Yes", async ({ page }) => {
  const created = await saveAnswering(page, "Yes");
  expect(created.url.searchParams.get("existingdb")).toBe("true");
  expect(created.body.Backup.DBPath).toBe(EXISTING_DB);
});

test("ngax creates a new local database when the answer is No", async ({ page }) => {
  const created = await saveAnswering(page, "No");
  expect(created.url.searchParams.get("existingdb")).toBeNull();
  expect(created.body.Backup.DBPath ?? null).toBeNull();
});
