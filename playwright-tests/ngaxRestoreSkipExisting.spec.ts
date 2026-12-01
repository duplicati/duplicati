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

// A restore to the original location that keeps the files already there, and restores only
// the missing ones (issue #1966)
test("ngax restores only the missing files when told to keep the existing ones", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-skip-existing-source-"));
  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-skip-existing-target-"));
  const kept = path.join(source, "kept.txt");
  const missing = path.join(source, "missing.txt");
  fs.writeFileSync(kept, "as backed up");
  fs.writeFileSync(missing, "to be restored");

  const name = `Skip existing backup ${Date.now()}`;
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

    fs.writeFileSync(kept, "changed since");
    fs.rmSync(missing);

    // The restore request is kept, to check what the page sends
    const restoreRequest = page.waitForRequest(
      (request) => request.method() == "POST" && request.url().endsWith(`/backup/${id}/restore`),
    );

    await page.goto(`${NGAX_URL}#/restore/${id}`);
    const tree = page.locator("#restore_file_picker");
    await expect(page.locator("#restoreversion")).toBeVisible({ timeout: 30000 });

    // The single root is the source folder; checking it selects everything
    const root = tree.locator("li").first();
    await expect(root).toBeVisible({ timeout: 30000 });
    await root.locator(":scope > div > a.check").click();
    await page.getByText("Continue", { exact: true }).click();

    await page.locator("#restoretooriginalpath").check();
    await page.locator("#restoreskipexisting").check();
    await expect(page.locator("label[for=restoreskipexisting]")).toHaveText(
      "Keep existing files and restore only the missing ones",
    );
    await page.locator("a.submit", { hasText: "Restore" }).click();

    const body = (await restoreRequest).postDataJSON();
    expect(body.options).toEqual({ "skip-existing-files": "true" });
    expect(body.overwrite).toBe(false);

    await expect(page.getByText("Your files and folders have been restored successfully.")).toBeVisible({
      timeout: 60000,
    });
    await waitUntilIdle(page);

    expect(fs.readFileSync(kept, "utf8")).toBe("changed since");
    expect(fs.readFileSync(missing, "utf8")).toBe("to be restored");
    expect(fs.readdirSync(source).sort()).toEqual(["kept.txt", "missing.txt"]);
  } finally {
    await waitUntilIdle(page);
    await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    fs.rmSync(target, { recursive: true, force: true });
  }
});
