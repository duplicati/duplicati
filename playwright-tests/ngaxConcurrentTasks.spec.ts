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
    // The icon of the backup, too
    for (const name of names.slice(0, 2))
      await expect(backupTask(page, name).locator('img[src="img/backuprunning.png"]')).toBeVisible();
    const idle = backupTask(page, names[2]);
    await expect(idle.locator("a.action-link", { hasText: "Run now" })).toBeVisible();
    await expect(idle.getByText("Running", { exact: true })).toBeHidden();
  } finally {
    for (const id of ids)
      await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
  }
});

// The server state has two running tasks. The progress endpoint without a task ID gives that
// of the task that started last, so the page has to ask for each by its ID (issue #2775)
test("ngax shows the progress of every running task, and stops the chosen one", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const folders: string[] = [];
  const ids: string[] = [];
  const names: string[] = [];
  try {
    for (const label of ["one", "two"]) {
      const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-statusbar-source-"));
      const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-statusbar-target-"));
      folders.push(source, target);
      const name = `Status bar ${label} ${Date.now()}`;
      const defaults: any = await callApi(page, "get", "/backupdefaults");
      defaults.Backup.Name = name;
      defaults.Backup.Sources = [source + path.sep];
      defaults.Backup.TargetURL = "file://" + target;
      defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
      const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
      ids.push(String(created.ID));
      names.push(name);
    }

    // The third task belongs to no backup and has no progress
    let running = [
      { Item1: 999997, Item2: ids[0] },
      { Item1: 999998, Item2: ids[1] },
      { Item1: 999999, Item2: null as string | null },
    ];
    let sendState = () => {};
    await page.routeWebSocket(/\/notifications/, (ws) => {
      const server = ws.connectToServer();
      let last: any = null;
      const send = () => {
        if (last === null) return;
        last.ActiveTask = running[0] ?? null;
        last.ActiveTasks = running;
        last.SchedulerQueueIds = [];
        ws.send(JSON.stringify(last));
      };
      sendState = send;
      server.onMessage((message) => {
        const data = JSON.parse(String(message));
        if (!("ActiveTask" in data)) return ws.send(message);
        last = data;
        send();
      });
    });
    await page.route("**/api/v1/progressstate*", (route) => {
      const taskid = new URL(route.request().url()).searchParams.get("taskid");
      const progress: Record<string, unknown> = {
        "999997": { TaskID: 999997, Phase: "Backup_Compact", OverallProgress: 0, CurrentFilename: "file-one.txt", CurrentFilesize: 100, CurrentFileoffset: 25 },
        "999998": { TaskID: 999998, Phase: "Backup_VerifyDatabase", OverallProgress: 0.4, CurrentFilename: "file-two.txt", CurrentFilesize: 100, CurrentFileoffset: 50 },
      };
      const data = progress[taskid ?? "999998"];
      return data === undefined
        ? route.fulfill({ status: 404, contentType: "application/json", body: "{}" })
        : route.fulfill({ contentType: "application/json", body: JSON.stringify(data) });
    });
    await page.reload();

    // The bar has the first task, with its own progress
    const bar = page.locator("div.state > div.content");
    await expect(bar).toContainText(names[0], { timeout: 15000 });
    await expect(bar).toContainText("Compacting remote data …", { timeout: 15000 });
    await expect(page.locator("div.state > div.progress-bar")).toHaveAttribute("aria-valuenow", "95");

    // The others are in the list
    const toggle = page.locator("div.state a.other-tasks-toggle");
    const others = page.locator("div.state ul.other-tasks > li");
    await expect(toggle).toHaveText("+2");
    await expect(others).toHaveCount(0);
    await toggle.click();
    await expect(others).toHaveCount(2);
    await expect(others.nth(0)).toBeInViewport({ ratio: 1 });
    await expect(others.nth(0)).toContainText(names[1]);
    await expect(others.nth(0)).toContainText("Verifying local database …");
    await expect(others.nth(0).locator("div.progress-bar")).toHaveAttribute("aria-valuenow", "40");
    await expect(others.nth(1)).toContainText("Running task:");
    await expect(others.nth(1)).toBeInViewport({ ratio: 1 });

    // Each backup on the home page has its own file
    await expect(backupTask(page, names[0])).toContainText("file-one.txt");
    await expect(backupTask(page, names[1])).toContainText("file-two.txt");

    // The button in the list stops that task only
    await page.route("**/api/v1/task/*/stop", (route) => route.fulfill({ contentType: "application/json", body: "{}" }));
    await others.nth(0).locator("button.stop").click();
    const dialog = page.locator("div.modal-dialog");
    await expect(dialog.locator("a.button", { hasText: "Stop all tasks" })).toBeVisible();
    const stop = page.waitForRequest((r) => r.method() === "POST" && r.url().endsWith("/stop"));
    await dialog.locator("a.button", { hasText: "Stop after the current file" }).click();
    expect((await stop).url()).toContain("/api/v1/task/999998/stop");
    await expect(others.nth(0).getByText("Stopping after the current file:")).toBeVisible();
    await expect(bar.getByText("Stopping after the current file:")).toBeHidden();

    // When the first task ends, the next one takes its place in the bar
    running = [running[1]];
    sendState();
    await expect(bar).toContainText(names[1]);
    await expect(toggle).toBeHidden();
    await expect(others).toHaveCount(0);

    running = [];
    sendState();
    await expect(page.locator("div.state button.stop")).toBeHidden();
    await expect(bar).toContainText("No scheduled tasks");
  } finally {
    await page.unrouteAll({ behavior: "ignoreErrors" });
    for (const id of ids)
      await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
  }
});
