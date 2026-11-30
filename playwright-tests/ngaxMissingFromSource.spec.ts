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

// The restore tree can show only the files that are no longer in the source, to find what
// was deleted (issue #2669)
test("ngax shows only the files that are no longer in the source", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-missing-source-"));
  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-missing-target-"));
  fs.writeFileSync(path.join(source, "kept.txt"), "kept");
  fs.mkdirSync(path.join(source, "sub"));
  fs.writeFileSync(path.join(source, "sub", "deleted.txt"), "deleted");

  const name = `Missing files backup ${Date.now()}`;
  const defaults: any = await callApi(page, "get", "/backupdefaults");
  defaults.Backup.Name = name;
  defaults.Backup.Sources = [source + path.sep];
  defaults.Backup.TargetURL = "file://" + target;
  defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
  const created: any = await callApi(page, "post", "/backups", {
    Backup: defaults.Backup,
    Schedule: null,
  });
  const id = String(created.ID);

  try {
    const backup: any = await callApi(page, "post", `/backup/${id}/run`);
    await expect
      .poll(async () => ((await callApi(page, "get", `/task/${backup.ID}`)) as any).Status, {
        timeout: 60000,
      })
      .toBe("Completed");
    await waitUntilIdle(page);

    fs.rmSync(path.join(source, "sub", "deleted.txt"));

    await page.goto(`${NGAX_URL}#/restore/${id}`);
    const tree = page.locator("#restore_file_picker");
    await expect(page.locator("#restoreversion")).toBeVisible({ timeout: 30000 });
    await expect(tree.getByText("kept.txt", { exact: true })).toBeVisible({ timeout: 30000 });

    const listRequest = page.waitForRequest((request) => request.url().includes("missing-only=true"));
    await page.locator("label[for=missingonly]").click();
    expect((await listRequest).url()).toContain(`/backup/${id}/files?`);

    await expect(tree.getByText("deleted.txt", { exact: true })).toBeVisible({ timeout: 30000 });
    await expect(tree.getByText("kept.txt", { exact: true })).toHaveCount(0);

    // Without the check, the whole tree is back
    await page.locator("label[for=missingonly]").click();
    await expect(tree.getByText("kept.txt", { exact: true })).toBeVisible({ timeout: 30000 });
  } finally {
    await waitUntilIdle(page);
    await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    fs.rmSync(target, { recursive: true, force: true });
  }
});
