import { Browser, expect, Page, test } from "@playwright/test";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";
const RESTRICTED_PASSWORD = "restricted-login-test";
const BACKUP_NAME = `Restricted login ${Date.now()}`;

test.use({ locale: "en-US" });

async function login(page: Page, password: string) {
  // After a successful login the page continues to the new UI, which refreshes the
  // login token while it loads. Leaving it halfway can leave ngax with a token the
  // server already replaced, so stop at an empty page instead.
  const rootUrl = `${SERVER_URL}/`;
  await page.route(rootUrl, (route) =>
    route.fulfill({ contentType: "text/html", body: "<html></html>" }),
  );
  await page.goto(LOGIN_URL);
  await page.fill("#login-password", password);
  await page.click("#login-button");
  await page.waitForURL(rootUrl);
  await page.unroute(rootUrl);
}

// Calls the server API through the page's own AppService, which holds the login token
function callApi(page: Page, method: "get" | "post" | "delete", url: string, body?: unknown) {
  return page.evaluate(
    ([method, url, body]) =>
      new Promise<any>((resolve, reject) => {
        const appService = (window as any).angular.element(document.body).injector().get("AppService");
        appService[method](url, body).then(
          (response: any) => resolve(response.data),
          (error: any) => reject(new Error(`${method} ${url}: ${error.status}`)),
        );
      }),
    [method, url, body] as const,
  );
}

async function removeRestrictedLogin(page: Page) {
  await page.evaluate(
    () =>
      new Promise<void>((resolve) => {
        const appService = (window as any).angular.element(document.body).injector().get("AppService");
        appService.requestV2("DELETE", "/restricted-login").then(resolve, resolve);
      }),
  );
}

// Opens the page with the restricted login in a browser window of its own, and collects the
// requests that the server refuses. The page must not make any.
async function openRestricted(browser: Browser, hash: string) {
  const context = await browser.newContext({ locale: "en-US", viewport: { width: 1280, height: 1000 } });
  const page = await context.newPage();
  const refused: string[] = [];
  page.on("response", (r) => {
    if (r.status() === 403) refused.push(`${r.request().method()} ${r.url()}`);
  });
  await login(page, RESTRICTED_PASSWORD);
  await page.goto(`${NGAX_URL}${hash}`);
  await expect(page.locator(".tasklist .task", { hasText: BACKUP_NAME })).toBeVisible();
  return { context, page, refused };
}

// Turns the restricted login on or changes it, on the settings page
async function saveOnSettingsPage(page: Page, button: string, level: string, password: string, roots: string) {
  await page.selectOption("#restrictedLoginLevel", level);
  await page.fill("#restrictedLoginPassword", password);
  await page.fill("#restrictedLoginConfirm", password);
  if (level === "Restore") await page.fill("#restrictedLoginRoots", roots);
  const saved = page.waitForResponse(
    (r) => r.url().endsWith("/api/v2/restricted-login") && r.request().method() === "PUT",
  );
  await page.click(button);
  expect((await (await saved).json()).Success).toBe(true);
  await expect(page.locator("#saveRestrictedLogin")).toBeEnabled();
}

test("ngax shows the restricted login what it can use", async ({ page, browser }) => {
  test.setTimeout(120_000);
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), "ngax-restricted-"));
  const source = path.join(folder, "source");
  const target = path.join(folder, "restore");
  fs.mkdirSync(source);
  fs.mkdirSync(target);
  fs.writeFileSync(path.join(source, "report.txt"), "restricted");

  await login(page, WEBSERVICE_PASSWORD);
  await page.goto(`${NGAX_URL}#/settings`);
  await expect(page.locator("#addRestrictedLogin")).toBeVisible();
  const defaults = await callApi(page, "get", "/backupdefaults");
  Object.assign(defaults.Backup, {
    Name: BACKUP_NAME,
    TargetURL: `file://${path.join(folder, "backup")}`,
    Sources: [source + path.sep],
    Settings: [{ Name: "--no-encryption", Value: "true" }],
  });
  const backup = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });

  try {
    // Without a password it is not turned on
    await page.click("#addRestrictedLogin");
    await expect(page.getByText("Cannot use empty password")).toBeVisible();
    await page.locator(".modal-dialog .button").first().click();

    await saveOnSettingsPage(page, "#addRestrictedLogin", "Restore", RESTRICTED_PASSWORD, target);

    // A page with the setup leads to the home page
    let restricted = await openRestricted(browser, "#/settings");
    let view = restricted.page;
    await expect(view.locator("#mainmenu li a:visible")).toHaveText(["Home", "Restore", "About", "Log out"]);
    await expect(view.locator("button.throttle:visible")).toHaveCount(0);
    await expect(view.locator("button.pause:visible")).toHaveCount(1);

    const task = view.locator(".tasklist .task", { hasText: BACKUP_NAME });
    await task.locator("a").first().click();
    await expect(task.locator(".taskmenu p:visible")).toHaveText(["Run now", "Restore files …"]);
    await task.locator(".taskmenu p", { hasText: "Run now" }).click();
    await expect(task.getByText("1 Version")).toBeVisible({ timeout: 60_000 });

    // Restore to a folder the login can use, keeping the files that are there
    await view.goto(`${NGAX_URL}#/restorestart`);
    const restoreWizard = view.locator(".restorewizard");
    await expect(restoreWizard.locator(`label[for="backup-${backup.ID}"]`)).toBeVisible();
    await expect(restoreWizard.locator("#direct")).toHaveCount(0);
    await expect(restoreWizard.locator("#import")).toHaveCount(0);
    await view.goto(`${NGAX_URL}#/restore/${backup.ID}`);
    await expect(view.locator("#restore-file-picker li").first()).toBeVisible();
    await view.locator("#restore-file-picker a.check").first().click();
    await view.locator(".buttons a", { hasText: "Continue" }).click();
    await expect(view.locator("#restore-roots")).toContainText(target);
    await view.check("#restoretonewpath");
    await expect(view.locator("#restore_path")).toHaveValue(target);
    await expect(view.locator("#file_targetFolderPathAdd")).toBeHidden();
    await view.check("#restoreskipexisting");
    await view.locator(".buttons a", { hasText: /^Restore$/ }).click();
    await expect(view.getByText("Your files and folders have been restored successfully.")).toBeVisible({ timeout: 60_000 });
    expect(fs.readFileSync(path.join(target, "report.txt"), "utf8")).toBe("restricted");
    expect(restricted.refused).toEqual([]);
    await restricted.context.close();

    // With the lowest level, nothing can be started
    await saveOnSettingsPage(page, "#saveRestrictedLogin", "Read", "", "");
    restricted = await openRestricted(browser, "#/restorestart");
    view = restricted.page;
    await expect(view.locator("#mainmenu li a:visible")).toHaveText(["Home", "About", "Log out"]);
    await expect(view.locator("button.pause:visible")).toHaveCount(0);
    await expect(view.getByText("Run now").locator("visible=true")).toHaveCount(0);
    await view.goto(`${NGAX_URL}#/about`);
    await expect(view.getByText("Check for updates now")).toBeHidden();
    await expect(view.getByText("Show log")).toHaveCount(0);
    expect(restricted.refused).toEqual([]);
    await restricted.context.close();

    // The restricted login is removed on the settings page
    await page.click("#removeRestrictedLogin");
    await page.locator(".modal-dialog .button", { hasText: "OK" }).click();
    await expect(page.locator("#addRestrictedLogin")).toBeVisible();
  } finally {
    await removeRestrictedLogin(page);
    await callApi(page, "delete", `/backup/${backup.ID}?delete-remote-files=false&force=true`);
    fs.rmSync(folder, { recursive: true, force: true });
  }
});
