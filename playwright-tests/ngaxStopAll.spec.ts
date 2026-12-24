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


// While a task runs and others wait behind it, the stop dialog offers to remove the waiting
// ones too, so they do not start one after the other (issue #3179)
test("ngax stops the running task and removes the waiting ones", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-stopall-source-"));
  const targets: string[] = [];
  const ids: string[] = [];
  for (const name of ["one", "two"]) {
    const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-stopall-target-"));
    targets.push(target);
    const defaults: any = await callApi(page, "get", "/backupdefaults");
    defaults.Backup.Name = `Stop all ${name} ${Date.now()}`;
    defaults.Backup.Sources = [source + path.sep];
    defaults.Backup.TargetURL = "file://" + target;
    defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
    const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
    ids.push(String(created.ID));
  }

  try {
    // A paused server keeps both runs in the queue
    await callApi(page, "post", "/serverstate/pause");
    for (const id of ids) await callApi(page, "post", `/backup/${id}/run`);

    // The server reports a running task over the websocket, so the stop button shows
    await page.routeWebSocket(/\/notifications/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((message) => {
        const data = JSON.parse(String(message));
        data.ActiveTask = { Item1: 999999, Item2: ids[0] };
        data.ActiveTasks = [data.ActiveTask];
        ws.send(JSON.stringify(data));
      });
    });
    await page.route("**/api/v1/progressstate?taskid=*", (route) =>
      route.fulfill({ contentType: "application/json", body: JSON.stringify({ Phase: "Backup_ProcessingFiles", OverallProgress: 0 }) }),
    );
    await page.reload();

    await page.locator("div.state button.stop").click();
    const dialog = page.locator("div.modal-dialog");
    await expect(dialog).toContainText("2 more tasks are waiting to run");
    const stopAll = page.waitForRequest((r) => r.url().endsWith("/api/v1/tasks/stop") && r.method() == "POST");
    await dialog.locator("a.button", { hasText: "Stop and remove the waiting tasks" }).click();
    await stopAll;

    await expect.poll(async () => ((await callApi(page, "get", "/tasks")) as any[]).length).toBe(0);
  } finally {
    await page.unrouteAll({ behavior: "ignoreErrors" });
    await callApi(page, "post", "/serverstate/resume");
    await waitUntilIdle(page);
    for (const id of ids) await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    for (const target of targets) fs.rmSync(target, { recursive: true, force: true });
  }
});
