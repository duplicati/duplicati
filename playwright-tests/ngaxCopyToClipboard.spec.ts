import { expect, Page, test } from "@playwright/test";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";
const TARGET_URL = "file:///tmp/duplicati-copy-url-test";

async function login(page: Page) {
  // Stop at an empty page after the login, so the new UI does not refresh the token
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

// Opens the "Copy URL" dialog of a backup whose destination is TARGET_URL
async function openCopyUrlDialog(page: Page) {
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    const response = await route.fetch({
      url: route.request().url().replace("/backup/42", "/backupdefaults"),
    });
    const data = await response.json();
    data.Backup.ID = "42";
    data.Backup.Name = "Copy URL test";
    data.Backup.TargetURL = TARGET_URL;
    data.Backup.Sources = ["%HOME%"];
    await route.fulfill({ response, json: data });
  });

  await page.goto(`${NGAX_URL}#/edit/42`);
  await page.waitForLoadState("networkidle");
  await page.click("button.step2");
  await page.click("#threedotmenubutton_add_destination");
  await page.getByRole("link", { name: "Copy Destination URL to Clipboard" }).click();

  const dialog = page.locator("div.modal-dialog");
  await expect(dialog.locator(".title")).toHaveText("Copy URL");
  await expect(dialog.locator("#copytarget")).toHaveValue(new RegExp(`^${TARGET_URL}`));
  return dialog;
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
});

test("ngax copies the destination URL to the clipboard", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"], { origin: SERVER_URL });
  const dialog = await openCopyUrlDialog(page);
  const url = await dialog.locator("#copytarget").inputValue();

  const copy = dialog.locator("a[copy-to-clipboard]");
  await copy.click();

  await expect(copy).toHaveAttribute("aria-label", "Copied!");
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(url);
});

test("ngax copies the destination URL without navigator.clipboard", async ({ page }) => {
  // Pages served over plain http from another machine have no navigator.clipboard
  await page.addInitScript(() => {
    Object.defineProperty(Navigator.prototype, "clipboard", { get: () => undefined });
    document.addEventListener("copy", (e) => {
      const target = e.target as HTMLTextAreaElement;
      (window as any).copiedText = target.value.substring(target.selectionStart, target.selectionEnd);
    });
  });
  const dialog = await openCopyUrlDialog(page);
  const url = await dialog.locator("#copytarget").inputValue();

  const copy = dialog.locator("a[copy-to-clipboard]");
  await copy.click();

  await expect(copy).toHaveAttribute("aria-label", "Copied!");
  expect(await page.evaluate(() => (window as any).copiedText)).toBe(url);
});
