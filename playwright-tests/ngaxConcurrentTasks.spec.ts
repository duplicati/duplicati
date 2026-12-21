import { expect, Page, test } from "@playwright/test";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";
const SETTING = "max-concurrent-tasks";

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
function callApi(page: Page, method: "get" | "post" | "patch" | "delete", url: string, body?: unknown) {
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

// Waits until the settings page has filled in the server settings. The field is shown
// before that, and a save would then send the empty form
async function waitForSettings(page: Page) {
  await page.waitForFunction(() => {
    const field = document.querySelector("#maxConcurrentTasks");
    const scope = field && (window as any).angular.element(field).scope();
    return scope?.advancedOptions !== undefined && scope?.SystemInfo?.BrowserLocale !== undefined;
  });
}

async function saveSettings(page: Page) {
  const saved = page.waitForResponse(
    (r) => r.url().endsWith("/api/v1/serversettings") && r.request().method() === "PATCH",
  );
  await page.click("#save");
  expect((await saved).ok()).toBe(true);
}

test("ngax settings set the number of tasks that run at the same time", async ({ page }) => {
  await login(page);
  await page.goto(`${NGAX_URL}#/settings`);
  await waitForSettings(page);

  const field = page.locator("#maxConcurrentTasks");
  await expect(field).toHaveValue("1");
  await expect(page.locator(".sublabel", { hasText: "Two tasks for the same backup never run at the same time" })).toBeVisible();

  try {
    await field.fill("3");
    await saveSettings(page);
    const settings: any = await callApi(page, "get", "/serversettings");
    expect(settings[SETTING]).toBe("3");

    // The page is already at the settings, so going there again would not load them again
    await page.reload();
    await waitForSettings(page);
    await expect(field).toHaveValue("3");

    // A value that is not a positive number is saved as one
    await field.fill("0");
    await saveSettings(page);
    const after: any = await callApi(page, "get", "/serversettings");
    expect(after[SETTING]).toBe("1");
  } finally {
    // Leave the server as the other tests expect it
    await callApi(page, "patch", "/serversettings", { [SETTING]: "1" });
  }
});

function backupTask(page: Page, name: string) {
  return page.locator("div.tasklist div.task", { hasText: name });
}

test("ngax shows every running backup as running", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const folders: string[] = [];
  const ids: string[] = [];
  const names: string[] = [];
  try {
    for (const label of ["first", "second", "idle"]) {
      const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-concurrent-source-"));
      const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-concurrent-target-"));
      folders.push(source, target);
      const name = `Concurrent ${label} ${Date.now()}`;
      const defaults: any = await callApi(page, "get", "/backupdefaults");
      defaults.Backup.Name = name;
      defaults.Backup.Sources = [source + path.sep];
      defaults.Backup.TargetURL = "file://" + target;
      defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
      const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
      ids.push(String(created.ID));
      names.push(name);
    }

    // The server reports the running tasks in the server state, which the page gets over a
    // websocket, so mark the first two backups as running in each message
    await page.routeWebSocket(/\/notifications/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((message) => {
        const data = JSON.parse(String(message));
        if (data.Type === "legacystatus" || "ActiveTask" in data) {
          data.ActiveTask = { Item1: 999998, Item2: ids[0] };
          data.ActiveTasks = [
            { Item1: 999998, Item2: ids[0] },
            { Item1: 999999, Item2: ids[1] },
          ];
          data.SchedulerQueueIds = [];
        }
        ws.send(JSON.stringify(data));
      });
    });
    await page.reload();
    await page.waitForLoadState("networkidle");

    for (const name of names.slice(0, 2)) {
      const task = backupTask(page, name);
      await expect(task.getByText("Running", { exact: true })).toBeVisible({ timeout: 15000 });
      await expect(task.locator("a.action-link", { hasText: "Run now" })).toBeHidden();
    }
    const idle = backupTask(page, names[2]);
    await expect(idle.locator("a.action-link", { hasText: "Run now" })).toBeVisible();
    await expect(idle.getByText("Running", { exact: true })).toBeHidden();
  } finally {
    for (const id of ids)
      await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
  }
});
