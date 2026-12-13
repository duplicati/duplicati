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

// Serves an existing backup with the given settings, made from the defaults, and
// returns a function that gives the settings the page saves
async function editBackup(page: Page, settings: { Name: string; Value: string }[]) {
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    const response = await route.fetch({
      url: route.request().url().replace("/backup/42", "/backupdefaults"),
    });
    const data = await response.json();
    data.Backup.ID = "42";
    data.Backup.Name = "Size limited backup";
    data.Backup.TargetURL = "file:///tmp/duplicati-keep-size-test";
    data.Backup.Sources = ["%HOME%"];
    data.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }, ...settings];
    await route.fulfill({ response, json: data });
  });

  let saved: any = null;
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "PUT") return route.fallback();
    saved = route.request().postDataJSON();
    await route.fulfill({ json: {} });
  });

  await page.goto(`${NGAX_URL}#/edit/42`);
  await page.waitForLoadState("networkidle");
  await page.click("button.step5");

  return async () => {
    await page.click("#save");
    await expect.poll(() => saved, { timeout: 15000 }).not.toBeNull();
    return saved.Backup.Settings as { Name: string; Value: string }[];
  };
}

// --keep-size (issue #2030) deletes the oldest versions when the kept ones take
// more space than the limit, on top of the other retention options.
test("ngax saves the size limit set on the retention step", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  const save = await editBackup(page, []);

  await expect(page.locator("#limit-backup-size")).not.toBeChecked();
  await expect(page.locator("#keepSizeNumber")).toBeDisabled();

  await page.check("#limit-backup-size");
  await page.fill("#keepSizeNumber", "20");
  await page.selectOption("#keepSizeMultiplier", { label: "GByte" });

  const settings = await save();
  expect(settings.filter((x) => x.Name === "--keep-size")).toEqual([
    expect.objectContaining({ Name: "--keep-size", Value: "20GB" }),
  ]);
});

test("ngax shows a size limit from the advanced options in its field and can turn it off", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  const save = await editBackup(page, [{ Name: "--keep-size", Value: "5gb" }]);

  await expect(page.locator("#limit-backup-size")).toBeChecked();
  await expect(page.locator("#keepSizeNumber")).toHaveValue("5");
  await expect(page.locator("#keepSizeMultiplier option:checked")).toHaveText("GByte");
  // The option is shown once, in its own field, not again in the advanced options
  await expect(page.locator("#backupOptions")).not.toHaveValue(/keep-size/);

  await page.uncheck("#limit-backup-size");

  const settings = await save();
  expect(settings.some((x) => x.Name === "--keep-size")).toBe(false);
});
