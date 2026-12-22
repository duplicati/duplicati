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

async function openHome(page: Page) {
  await page.goto(`${NGAX_URL}#/home`);
  await page.waitForLoadState("networkidle");
}

// Loads the page again; going to the same address with another hash does not
async function reload(page: Page) {
  await page.reload();
  await page.waitForLoadState("networkidle");
}

// The schedules for the tag, as the server has them
async function schedulesFor(page: Page, tag: string) {
  const schedules: any = await callApi(page, "get", "/schedules");
  return (schedules as any[]).filter((x) => x.Tags.length == 1 && x.Tags[0] == tag);
}

// The backup IDs in the queue of the server, next first
async function queuedBackups(page: Page) {
  const state: any = await callApi(page, "get", "/serverstate");
  return (state.SchedulerQueueIds as { Item1: number; Item2: string }[]).map((x) => x.Item2);
}

// Backups with the same tag form a group with a schedule of its own (issue #2238)
test("ngax groups backups by tag and schedules and runs a group", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 1000 });
  await login(page);
  await openHome(page);

  const stamp = Date.now();
  const tag = `group-${stamp}`;
  const ids: Record<string, string> = {};
  const names: Record<string, string> = {};
  const folders: string[] = [];
  let sortOrder: string | null = null;
  try {
    for (const [key, tags] of [["first", [tag]], ["alone", []], ["second", [tag]]] as const) {
      const source = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-group-source-"));
      fs.writeFileSync(path.join(source, "file.txt"), `group ${key}`);
      const target = fs.mkdtempSync(path.join(os.tmpdir(), "duplicati-group-target-"));
      folders.push(source, target);
      const defaults: any = await callApi(page, "get", "/backupdefaults");
      defaults.Backup.Name = `Group ${key} ${stamp}`;
      defaults.Backup.Tags = tags;
      defaults.Backup.Sources = [source + path.sep];
      defaults.Backup.TargetURL = "file://" + target;
      defaults.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
      const created: any = await callApi(page, "post", "/backups", { Backup: defaults.Backup, Schedule: null });
      ids[key] = String(created.ID);
      names[key] = defaults.Backup.Name;
    }

    // The tag field shows the tags of a backup, and a tag typed there is saved
    await page.goto(`${NGAX_URL}#/edit/${ids.alone}`);
    await page.waitForLoadState("networkidle");
    await expect(page.locator("#tags")).toHaveValue("");
    await page.fill("#tags", ` ${tag}-other , ,${tag}-other`);
    await page.locator("#tags").blur();
    await page.click("button.step5");
    await page.click("#save");
    await expect.poll(async () => ((await callApi(page, "get", `/backup/${ids.alone}`)) as any).Backup.Tags, { timeout: 15000 })
      .toEqual([`${tag}-other`]);
    await page.goto(`${NGAX_URL}#/edit/${ids.first}`);
    await page.waitForLoadState("networkidle");
    await expect(page.locator("#tags")).toHaveValue(tag);

    // The plain list stays as it was until the grouped view is chosen
    await openHome(page);
    await expect(page.locator("div.task-group")).toHaveCount(0);
    await page.check("#groupbytag");

    const group = page.locator("div.task-group", { has: page.locator(".task-group-name", { hasText: new RegExp(`^${tag}$`) }) });
    await expect(group.locator(".task-group-count")).toHaveText("(2 backups)");
    await expect(group.locator("div.task")).toHaveCount(2);
    await expect(group.locator("div.task").nth(0)).toContainText(names.first);
    await expect(group.locator("div.task").nth(1)).toContainText(names.second);

    // The menu of a backup in a group opens, as in the plain list
    await group.locator("div.task", { hasText: names.first }).locator("a").first().click();
    await expect(group.locator("div.task", { hasText: names.first }).getByText("Run now").first()).toBeVisible();

    // A group can be closed and opened again
    await group.locator(".task-group-header a").click();
    await expect(group.locator("div.task-group-items")).toBeHidden();
    await group.locator(".task-group-header a").click();
    await expect(group.locator("div.task-group-items")).toBeVisible();

    // The choice is kept when the page is opened again
    await reload(page);
    await expect(page.locator("#groupbytag")).toBeChecked();

    // A schedule for the group is made on its own page
    await group.locator("a.group-schedule").click();
    await expect(page).toHaveURL(new RegExp(`#/groupschedule/${tag}$`));
    await expect(page.locator("#deleteGroupSchedule")).toBeHidden();
    await page.click("#saveGroupSchedule");
    await expect(page).toHaveURL(/#\/home$/);
    await expect.poll(async () => (await schedulesFor(page, tag)).length, { timeout: 15000 }).toBe(1);
    const [schedule] = await schedulesFor(page, tag);
    expect(schedule.Repeat).toBe("1D");
    expect(schedule.BackupIDs).toEqual([ids.first, ids.second]);
    await expect(group.locator("a.group-schedule")).toHaveText("Schedule: every 1D …", { timeout: 15000 });

    // Both backups of the group show the next run of the schedule. The page learns a new run time
    // only with the next event from the server, as for the schedule of one backup, so it is reloaded.
    await reload(page);
    for (const key of ["first", "second"])
      await expect(group.locator("div.task", { hasText: names[key] }).getByText("Next scheduled run:")).toBeVisible({ timeout: 15000 });

    // Changing the schedule keeps it the same schedule
    await group.locator("a.group-schedule").click();
    await page.selectOption("#group-repeat-run-multiplier", { label: "Weeks" });
    await page.click("#saveGroupSchedule");
    await expect.poll(async () => (await schedulesFor(page, tag)).map((x) => [x.ID, x.Repeat]), { timeout: 15000 })
      .toEqual([[schedule.ID, "1W"]]);

    // Running the group queues its backups in the order they were created, as the schedule runs them,
    // also when the page lists them the other way round. The sort order is a server setting.
    const settings: any = await callApi(page, "get", "/serversettings");
    sortOrder = settings["backup-list-sort-order"] ?? "";
    await callApi(page, "patch", "/serversettings", { "backup-list-sort-order": "-id" });
    await reload(page);
    await expect(group.locator("div.task").first()).toContainText(names.second);
    await callApi(page, "post", "/serverstate/pause");
    await expect
      .poll(() => page.evaluate(() => (window as any).angular.element(document.body).injector().get("ServerStatus").state.programState), { timeout: 15000 })
      .toBe("Paused");
    await group.locator("a.group-run").click();
    // As for one backup, the page offers to resume the paused server
    await page.getByRole("link", { name: "No", exact: true }).click();
    const ours = Object.values(ids);
    await expect.poll(async () => (await queuedBackups(page)).filter((x) => ours.includes(x)), { timeout: 15000 })
      .toEqual([ids.first, ids.second]);
    await expect(group.locator("a.group-run")).toBeHidden({ timeout: 15000 });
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

    // Deleting the schedule asks first
    await group.locator("a.group-schedule").click();
    await page.click("#deleteGroupSchedule");
    await page.getByRole("link", { name: "Yes", exact: true }).click();
    await expect(page).toHaveURL(/#\/home$/);
    await expect.poll(async () => (await schedulesFor(page, tag)).length, { timeout: 15000 }).toBe(0);
    await expect(group.locator("a.group-schedule")).toHaveText("Add schedule …", { timeout: 15000 });
  } finally {
    if (sortOrder != null) await callApi(page, "patch", "/serversettings", { "backup-list-sort-order": sortOrder });
    await callApi(page, "post", "/serverstate/resume");
    // A backup that is still queued or running cannot be deleted, so a failed test waits for them first
    await expect
      .poll(async () => {
        const state: any = await callApi(page, "get", "/serverstate");
        return state.ActiveTask == null && state.SchedulerQueueIds.length == 0;
      }, { timeout: 60000 })
      .toBe(true);
    for (const x of await schedulesFor(page, tag)) await callApi(page, "delete", `/schedule/${x.ID}`);
    for (const id of Object.values(ids))
      await callApi(page, "delete", `/backup/${id}?delete-local-db=true&delete-remote-files=false`);
    for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
  }
});

// A server without schedules for tags still groups the backups, without the schedule links
test("ngax hides the group schedule links when the server has no schedules for tags", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
  await page.route("**/api/v1/schedules", (route) => route.fulfill({ status: 404, body: "" }));
  await page.route("**/api/v1/backups*", async (route) => {
    const response = await route.fetch();
    const data = await response.json();
    data.push({ Backup: { ID: "99999", Name: "Old server backup", Tags: ["old-group"], Metadata: {} } });
    await route.fulfill({ response, json: data });
  });
  await openHome(page);
  await page.check("#groupbytag");

  const group = page.locator("div.task-group", { hasText: "old-group" });
  await expect(group.locator("div.task")).toHaveCount(1);
  await expect(group.locator("a.group-run")).toBeVisible();
  await expect(group.locator("a.group-schedule")).toBeHidden();
});
