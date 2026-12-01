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

// The restore tree lists the versions of the backup that have a file, with its size in
// each, and choosing one restores the file from that version (issue #72)
test("ngax lists the versions of a file in the restore tree", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-versions-source-"));
  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-versions-target-"));
  const grown = path.join(source, "grown.txt");
  const added = path.join(source, "added.txt");

  const name = `File versions backup ${Date.now()}`;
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
    // Three versions: the file grows from 10 to 25 to 40 bytes, and the other file is
    // only in the newest version
    for (const size of [10, 25, 40]) {
      fs.writeFileSync(grown, "x".repeat(size));
      if (size == 40) fs.writeFileSync(added, "new");
      const task: any = await callApi(page, "post", `/backup/${id}/run`);
      await expect
        .poll(async () => ((await callApi(page, "get", `/task/${task.ID}`)) as any).Status, {
          timeout: 60000,
        })
        .toBe("Completed");
      await waitUntilIdle(page);
    }

    await page.goto(`${NGAX_URL}#/restore/${id}`);
    const tree = page.locator("#restore_file_picker");
    await expect(page.locator("#restoreversion")).toBeVisible({ timeout: 30000 });

    // A single source folder is opened by itself, in the newest version
    const file = (fileName: string) =>
      tree.locator("li").filter({ has: page.locator(":scope > div > span", { hasText: fileName }) });
    await expect(file("grown.txt")).toBeVisible({ timeout: 30000 });

    await file("grown.txt").locator(":scope > div > a.versions").click();
    const versions = file("grown.txt").locator(":scope > ul.file-versions > li.file-version");
    await expect(versions).toHaveCount(3);
    await expect(versions.nth(0)).toContainText("0: ");
    await expect(versions.nth(0)).toContainText("40 bytes");
    await expect(versions.nth(1)).toContainText("1: ");
    await expect(versions.nth(1)).toContainText("25 bytes");
    await expect(versions.nth(2)).toContainText("2: ");
    await expect(versions.nth(2)).toContainText("10 bytes");
    await expect(versions.nth(0)).toHaveClass(/current/);

    // The file added last is only in the newest version
    await file("added.txt").locator(":scope > div > a.versions").click();
    const addedVersions = file("added.txt").locator(":scope > ul.file-versions > li.file-version");
    await expect(addedVersions).toHaveCount(1);
    await expect(addedVersions.nth(0)).toContainText("0: ");
    await expect(addedVersions.nth(0)).toContainText("3 bytes");

    // Choosing a version selects it for the restore, with the file selected
    await versions.nth(1).locator("a").click();
    await expect(page.locator("#restoreversion option:checked")).toHaveText(/^1: /);
    const selected = await page.evaluate(
      () => (window as any).angular.element(document.getElementById("restoreversion")).scope().Selected,
    );
    expect(selected.map((x: string) => x.toLowerCase())).toEqual([grown.toLowerCase()]);
  } finally {
    await waitUntilIdle(page);
    await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    fs.rmSync(target, { recursive: true, force: true });
  }
});
