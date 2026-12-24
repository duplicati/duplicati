import { expect, Page, test } from "@playwright/test";
import { execFileSync } from "child_process";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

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

// Calls the server API through the page's own AppService, which holds the login token
function callApi(page: Page, method: "get" | "post" | "delete", url: string, body?: unknown) {
  return page.evaluate(
    ([method, url, body]) =>
      new Promise((resolve, reject) => {
        const appService = (window as any).angular
          .element(document.body)
          .injector()
          .get("AppService");
        appService[method](url, body).then(
          (response: any) => resolve(response.data),
          (error: any) => reject(new Error(`${method} ${url}: ${error.status}`)),
        );
      }),
    [method, url, body] as const,
  );
}

async function waitUntilIdle(page: Page) {
  await expect
    .poll(
      async () => {
        const state: any = await callApi(page, "get", "/serverstate");
        return state.ActiveTask == null && state.SchedulerQueueIds.length == 0;
      },
      { timeout: 60000 },
    )
    .toBe(true);
}

// Takes away the right to read a file, and returns a function that gives it back
function makeUnreadable(file: string) {
  if (process.platform == "win32") {
    const user = os.userInfo().username;
    execFileSync("icacls", [file, "/deny", `${user}:(RD)`]);
    return () => execFileSync("icacls", [file, "/remove:d", user]);
  }

  fs.chmodSync(file, 0o000);
  return () => fs.chmodSync(file, 0o644);
}

async function runBackup(page: Page, id: string, status: string) {
  const task: any = await callApi(page, "post", `/backup/${id}/run`);
  await expect
    .poll(async () => ((await callApi(page, "get", `/task/${task.ID}`)) as any).Status, {
      timeout: 60000,
    })
    .toBe(status);
  await waitUntilIdle(page);
}

// A version that lacks files the backup could not read looks like any other version, so the
// restore page marks it, also when restoring without the local database (issue #2346)
test("ngax marks a version that lacks files the backup could not read", async ({ page }) => {
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-skipped-source-"));
  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-skipped-target-"));
  const locked = path.join(source, "locked.txt");
  fs.writeFileSync(path.join(source, "readable.txt"), "readable");
  fs.writeFileSync(locked, "first");

  const defaults: any = await callApi(page, "get", "/backupdefaults");
  defaults.Backup.Name = `Skipped files backup ${Date.now()}`;
  defaults.Backup.Sources = [source + path.sep];
  defaults.Backup.TargetURL = "file://" + target;
  defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
  const created: any = await callApi(page, "post", "/backups", {
    Backup: defaults.Backup,
    Schedule: null,
  });
  const id = String(created.ID);
  let makeReadable = () => {};

  const options = page.locator("#restoreversion option");
  const notice = page.locator("#version-skipped-paths");

  try {
    await runBackup(page, id, "Completed");
    fs.writeFileSync(locked, "second, longer");
    makeReadable = makeUnreadable(locked);
    await runBackup(page, id, "Completed");

    await page.goto(`${NGAX_URL}#/restore/${id}`);
    await expect(options).toHaveText([/^0: .* \(1 skipped\)$/, /^1: (?!.*skipped)/], { timeout: 30000 });
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("could not read 1 file or folder");
    await expect(page.locator("#version-incomplete-paths")).toBeHidden();

    // The older version has the file
    await page.locator("#restoreversion").selectOption({ index: 1 });
    await expect(notice).toBeHidden();

    // Without the local database, the mark is read with the files of the version
    const temporary: any = await callApi(page, "post", "/backups?temporary=true", {
      Backup: defaults.Backup,
    });
    await page.goto(`${NGAX_URL}#/restore/${temporary.ID}`);
    await expect(notice).toBeVisible({ timeout: 60000 });
    await expect(options).toHaveText([/^0: .* \(1 skipped\)$/, /^1: (?!.*skipped)/]);
  } finally {
    makeReadable();
    await waitUntilIdle(page);
    // The warning about the file would cover the page in the tests that run after this one
    for (const notification of (await callApi(page, "get", "/notifications")) as any[])
      if (notification.BackupID == id) await callApi(page, "delete", `/notification/${notification.ID}`);
    await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    fs.rmSync(target, { recursive: true, force: true });
  }
});
