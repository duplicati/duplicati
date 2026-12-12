import { expect, Page, test } from "@playwright/test";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";

const SERVER_URL = process.env.SERVER_URL || "http://localhost:8200";
const LOGIN_URL = `${SERVER_URL}/login.html`;
const NGAX_URL = `${SERVER_URL}/ngax/index.html`;
const WEBSERVICE_PASSWORD = process.env.WEBSERVICE_PASSWORD || "easy1234";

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

function backupTask(page: Page, name: string) {
  return page.locator("div.tasklist div.task", { hasText: name });
}

// The backup IDs in the queue of the server, next first
async function queuedBackups(page: Page) {
  const state: any = await callApi(page, "get", "/serverstate");
  return (state.SchedulerQueueIds as { Item1: number; Item2: string }[]).map((x) => x.Item2);
}

// A queued backup can be moved in the queue or taken out of it (issue #3710)
test("ngax moves a queued backup in the queue and removes it", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");

  const stamp = Date.now();
  const ids: string[] = [];
  const names: string[] = [];
  const folders: string[] = [];
  try {
    for (const n of [1, 2, 3]) {
      const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-queue-order-source-"));
      fs.writeFileSync(path.join(source, "file.txt"), `queue ${n}`);
      const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-queue-order-target-"));
      folders.push(source, target);
      const name = `Queue order ${n} ${stamp}`;
      const defaults: any = await callApi(page, "get", "/backupdefaults");
      defaults.Backup.Name = name;
      defaults.Backup.Sources = [source + path.sep];
      defaults.Backup.TargetURL = "file://" + target;
      defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
      const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
      ids.push(String(created.ID));
      names.push(name);
    }

    // A paused server keeps the runs in the queue, in the order they were asked for
    await callApi(page, "post", "/serverstate/pause");
    for (const id of ids) await callApi(page, "post", `/backup/${id}/run`);
    await expect.poll(() => queuedBackups(page), { timeout: 15000 }).toEqual(ids);
    await page.reload();
    await page.waitForLoadState("networkidle");

    const [first, second, third] = names.map((x) => backupTask(page, x));
    await expect(third.getByText("Queued to run")).toBeVisible({ timeout: 15000 });

    // The first cannot move up and the last cannot move down
    await expect(first.locator("a.queue-move-up")).toBeHidden();
    await expect(first.locator("a.queue-move-down")).toBeVisible();
    await expect(second.locator("a.queue-move-up")).toBeVisible();
    await expect(third.locator("a.queue-move-down")).toBeHidden();

    await third.locator("a.queue-move-up").click();
    await expect.poll(() => queuedBackups(page), { timeout: 15000 }).toEqual([ids[0], ids[2], ids[1]]);

    await first.locator("a.queue-move-down").click();
    await expect.poll(() => queuedBackups(page), { timeout: 15000 }).toEqual([ids[2], ids[0], ids[1]]);

    // The links follow the new order once the server reports it
    await expect(third.locator("a.queue-move-up")).toBeHidden();
    await expect(second.locator("a.queue-move-down")).toBeHidden();

    await first.locator("a.queue-remove").click();
    await expect.poll(() => queuedBackups(page), { timeout: 15000 }).toEqual([ids[2], ids[1]]);
    await expect(first.locator("a.action-link", { hasText: "Run now" })).toBeVisible({ timeout: 15000 });
  } finally {
    // Let the queued runs finish before removing the backups
    await callApi(page, "post", "/serverstate/resume");
    await expect
      .poll(
        async () => {
          const state: any = await callApi(page, "get", "/serverstate");
          return state.ActiveTask == null && state.SchedulerQueueIds.length == 0;
        },
        { timeout: 60000 },
      )
      .toBe(true);
    for (const id of ids)
      await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
  }
});

test("ngax shows no queue links when the server cannot move or remove a waiting task", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);

  // An older server: no API extensions, and the backup is waiting in the queue
  await page.route("**/api/v1/systeminfo*", async (route) => {
    const response = await route.fetch();
    const data = await response.json();
    data.APIExtensions = [];
    await route.fulfill({ response, json: data });
  });

  const name = `Old server queue ${Date.now()}`;
  const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-queue-order-source-"));
  const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-queue-order-target-"));
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");
  const defaults: any = await callApi(page, "get", "/backupdefaults");
  defaults.Backup.Name = name;
  defaults.Backup.Sources = [source + path.sep];
  defaults.Backup.TargetURL = "file://" + target;
  defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
  const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
  const id = String(created.ID);

  try {
    await page.routeWebSocket(/\/notifications/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((message) => {
        const data = JSON.parse(String(message));
        if (data.Type === "legacystatus" || "SchedulerQueueIds" in data)
          data.SchedulerQueueIds = [{ Item1: 999998, Item2: "0" }, { Item1: 999999, Item2: id }];
        ws.send(JSON.stringify(data));
      });
    });
    await page.reload();
    await page.waitForLoadState("networkidle");

    const task = backupTask(page, name);
    await expect(task.getByText("Queued to run")).toBeVisible({ timeout: 15000 });
    await expect(task.locator("a.queue-move-up")).toBeHidden();
    await expect(task.locator("a.queue-remove")).toBeHidden();
  } finally {
    await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    fs.rmSync(source, { recursive: true, force: true });
    fs.rmSync(target, { recursive: true, force: true });
  }
});
