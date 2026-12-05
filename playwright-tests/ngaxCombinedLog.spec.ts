import { expect, Page, test } from "@playwright/test";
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

async function createBackup(page: Page, name: string, target: string) {
  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-combined-log-source-"));
  fs.writeFileSync(path.join(source, "a.txt"), "a");
  const defaults: any = await callApi(page, "get", "/backupdefaults");
  defaults.Backup.Name = name;
  defaults.Backup.Sources = [source + path.sep];
  defaults.Backup.TargetURL = "file://" + target;
  defaults.Backup.Settings = [
    { Name: "--no-encryption", Value: "true" },
    { Name: "--number-of-retries", Value: "0" },
  ];
  const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
  return created.ID as string;
}

// The log page of a backup lists the server log for that backup with its own log, so a run
// that failed before the backup wrote its log is seen there (#1152)
test("ngax lists the server log of a backup on its log page", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  // A destination that is a file, so the run fails
  const notAFolder = path.join(fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-combined-log-target-")), "file");
  fs.writeFileSync(notAFolder, "");
  const name = `Combined log failing ${Date.now()}`;
  const id = await createBackup(page, name, notAFolder);

  await callApi(page, "post", `/backup/${id}/run`);
  await waitUntilIdle(page);

  await page.goto(`${NGAX_URL}#/log/${id}`);
  // The failed run is written to the server log with the name of the backup
  const serverLine = page
    .locator(".entries.backuplog li .entryline", { hasText: "Server log" })
    .filter({ hasText: `"${name}"` })
    .first();
  await expect(serverLine).toBeVisible({ timeout: 15000 });

  // Opening the line shows the exception of the server log entry
  await serverLine.click();
  await expect(page.locator(".entries.backuplog li .exceptiontext:visible").first()).toBeVisible();
});

test("ngax says when a backup has no local log yet", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-combined-log-never-"));
  const id = await createBackup(page, `Combined log never run ${Date.now()}`, target);

  await page.goto(`${NGAX_URL}#/log/${id}`);
  await expect(page.getByText("This backup has no local database yet, so only the messages of the server log are listed.")).toBeVisible({ timeout: 15000 });
});
