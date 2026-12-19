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
    data.Backup.Name = "RAID 0 backup";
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
  return saved.backup.TargetURL as string;
}

// The destinations of a raid0 url, in the order of their numbers
function destinations(url: string) {
  const params = new URLSearchParams(url.substring(url.indexOf("?") + 1));
  const result: string[] = [];
  for (let i = 1; params.has(`raid0-destination-${i}`); i++)
    result.push(params.get(`raid0-destination-${i}`)!);
  return result;
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
});

// RAID 0 takes its destinations as numbered options that each hold a full url (issue #479)
test("ngax builds the RAID 0 destinations from the list of urls", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");

  await page.selectOption("#type", { label: "RAID 0 (striping)" });
  await expect(page.locator("#raid0-destination-1")).toBeVisible();
  await expect(page.locator("#raid0-destination-2")).toBeVisible();
  await expect(page.locator("#raid0-destination-3")).toHaveCount(0);
  await expect(page.locator("#raid0-remove-1")).toBeHidden();

  await page.click("#raid0-add");
  await page.fill("#raid0-destination-1", "file:///mnt/disk1/backup");
  await page.fill("#raid0-destination-2", "s3://bucket/folder?auth-username=key&auth-password=secret");
  await page.fill("#raid0-destination-3", "ssh://example.com/backup?auth-username=jane");

  // Removing the middle one numbers the others again without a gap
  await page.click("#raid0-remove-2");
  await expect(page.locator("#raid0-destination-3")).toHaveCount(0);

  const url = await save(page, saved);
  expect(url).toMatch(/^raid0:\/\/\?/);
  expect(destinations(url)).toEqual(["file:///mnt/disk1/backup", "ssh://example.com/backup?auth-username=jane"]);
});

test("ngax opens a RAID 0 url in the RAID 0 form and keeps it", async ({ page }) => {
  const stored =
    "raid0://?raid0-destination-1=" + encodeURIComponent("file:///mnt/disk1/backup") +
    "&raid0-destination-2=" + encodeURIComponent("file:///mnt/disk2/backup") +
    "&raid0-destination-3=" + encodeURIComponent("s3://bucket/folder?auth-username=key&auth-password=secret");
  const saved = await editDestination(page, stored);

  await expect(page.locator("#type")).toHaveValue("raid0");
  await expect(page.locator("#raid0-destination-1")).toHaveValue("file:///mnt/disk1/backup");
  await expect(page.locator("#raid0-destination-2")).toHaveValue("file:///mnt/disk2/backup");
  await expect(page.locator("#raid0-destination-3")).toHaveValue("s3://bucket/folder?auth-username=key&auth-password=secret");

  const url = await save(page, saved);
  expect(url).toBe(stored);
});

// The server sends stored destinations as asterisks, and puts each one back by the number of its option
test("ngax saves a stored RAID 0 backup whose destinations the server hides", async ({ page }) => {
  const masked = "***************";
  const saved = await editDestination(page, `raid0://?raid0-destination-1=${masked}&raid0-destination-2=${masked}`);

  await expect(page.locator("#type")).toHaveValue("raid0");
  await expect(page.locator("#raid0-destination-1")).toHaveValue(masked);
  await page.click("#raid0-add");
  await page.fill("#raid0-destination-3", "file:///mnt/disk3/backup");

  // Removing a hidden destination, or one before it, would move a stored url to another number
  await expect(page.locator("#raid0-remove-1")).toBeHidden();
  await expect(page.locator("#raid0-remove-2")).toBeHidden();
  await expect(page.locator("#raid0-remove-3")).toBeVisible();

  const url = await save(page, saved);
  expect(destinations(url)).toEqual([masked, masked, "file:///mnt/disk3/backup"]);
});

test("ngax does not save RAID 0 with an empty destination before another", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");
  const dialog = page.locator("div.modal-dialog");

  await page.selectOption("#type", { label: "RAID 0 (striping)" });
  await page.click("#raid0-add");
  await page.fill("#raid0-destination-1", "file:///mnt/disk1/backup");
  await page.fill("#raid0-destination-3", "file:///mnt/disk3/backup");
  await page.click("button.step5");
  await page.click("#save");
  await expect(dialog).toContainText("Destination 2 is empty");
  expect(saved.backup).toBeNull();
});

test("ngax does not save RAID 0 with one destination or a nested RAID 0", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");
  const dialog = page.locator("div.modal-dialog");

  await page.selectOption("#type", { label: "RAID 0 (striping)" });
  await page.fill("#raid0-destination-1", "file:///mnt/disk1/backup");
  await page.click("button.step5");
  await page.click("#save");
  await expect(dialog).toContainText("RAID 0 needs at least two destinations");
  await dialog.locator("a.button").click();

  await page.click("button.step2");
  await page.fill("#raid0-destination-2", "raid0://?raid0-destination-1=x");
  await page.click("button.step5");
  await page.click("#save");
  await expect(dialog).toContainText("Destination 2 is itself a RAID destination");
  expect(saved.backup).toBeNull();
});
