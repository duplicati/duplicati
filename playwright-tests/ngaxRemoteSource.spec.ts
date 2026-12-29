import { expect, Page, test } from "@playwright/test";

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

// Opens the source step of backup 42 with the given sources, and returns the
// backup that the editor saves
async function editSources(page: Page, sources: string[]) {
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    const response = await route.fetch({
      url: route.request().url().replace("/backup/42", "/backupdefaults"),
    });
    const data = await response.json();
    data.Backup.ID = "42";
    data.Backup.Name = "Mail backup";
    data.Backup.TargetURL = "file:///backups";
    data.Backup.Sources = sources;
    data.Backup.Settings = [{ Name: "--no-encryption", Value: "true" }];
    await route.fulfill({ response, json: data });
  });

  const saved: { backup: any } = { backup: null };
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "PUT") return route.fallback();
    saved.backup = route.request().postDataJSON().Backup;
    await route.fulfill({ json: {} });
  });

  await page.goto(`${NGAX_URL}#/edit/42`);
  await page.waitForLoadState("networkidle");
  await page.click("button.step3");
  return saved;
}

async function save(page: Page, saved: { backup: any }) {
  await page.click("button.step5");
  await page.click("#save");
  await expect.poll(() => saved.backup, { timeout: 15000 }).not.toBeNull();
  return saved.backup.Sources as string[];
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
});

test("ngax adds an IMAP mailbox as a remote source", async ({ page }) => {
  const saved = await editSources(page, ["%HOME%"]);

  await page.click("#remote-source-add");
  await page.selectOption("#source-type", { label: "IMAP mailbox" });
  await expect(page.locator("#imap-ssl")).toBeChecked();
  await page.fill("#imap-server", "imap.example.com");
  await page.fill("#imap-folder", "Archive/50% done?");
  await page.fill("#imap-username", "jane@example.com");
  await page.fill("#imap-password", "p&ss");

  // An unsaved source must not be lost without a word
  await page.click("button.step5");
  await page.click("#save");
  await expect(page.getByText("A remote source is still being edited")).toBeVisible();
  await page.getByText("OK", { exact: true }).click();
  expect(saved.backup).toBeNull();

  await page.click("#remote-source-save");
  const names = page.locator(".remote-source-name");
  await expect(names).toHaveText(["IMAP mailbox: imap.example.com/Archive/50% done?"]);

  const sources = await save(page, saved);
  expect(sources).toHaveLength(2);
  expect(sources[0]).toBe("%HOME%");
  expect(sources[1]).toMatch(
    /^@(\/|X:\\)dupl-imap-[a-z0-9]+\|imap:\/\/imap\.example\.com\/Archive\/50%25%20done%3F\?/,
  );
  const options = new URLSearchParams(sources[1].split("?").pop());
  expect(Object.fromEntries(options)).toEqual({
    "auth-username": "jane@example.com",
    "auth-password": "p&ss",
    "use-ssl": "true",
  });
});

test("ngax edits a remote source without changing where it is stored", async ({ page }) => {
  const prefix = "@/dupl-imap-abc123";
  const url = "imap://imap.example.com:1143/Old%20mail?auth-username=jane&auth-password=***************";
  const saved = await editSources(page, [`${prefix}|${url}`, "%HOME%"]);

  // The password is not shown, not even masked
  await expect(page.locator(".remote-source-name")).toHaveText([
    "IMAP mailbox: imap.example.com/Old mail",
  ]);
  await expect(page.locator("source-folder-picker")).not.toContainText("auth-password");

  await page.click(".remote-source-edit");
  await expect(page.locator("#imap-port")).toHaveValue("1143");
  await expect(page.locator("#imap-folder")).toHaveValue("Old mail");
  await expect(page.locator("#imap-ssl")).not.toBeChecked();
  await page.fill("#imap-folder", "New mail");

  // The server finds the stored password by the backup and the prefix
  let tested: any = null;
  await page.route("**/api/v1/remoteoperation/test?*", async (route) => {
    tested = { url: route.request().url(), body: route.request().postDataJSON() };
    await route.fulfill({ json: {} });
  });
  await page.locator("#remote-source-editor a.test-connection:visible").click();
  await expect(page.getByText("Connection worked!")).toBeVisible();
  await page.getByText("OK", { exact: true }).click();
  expect(tested.url).toContain("type=SourceProvider");
  expect(tested.body).toMatchObject({ backupId: "42", sourcePrefix: prefix });

  await page.click("#remote-source-save");
  const sources = await save(page, saved);
  expect(sources).toEqual([
    `${prefix}|imap://imap.example.com:1143/New%20mail?auth-username=jane&auth-password=***************`,
    "%HOME%",
  ]);
});

test("ngax adds a Nextcloud folder as a remote source", async ({ page }) => {
  const saved = await editSources(page, ["%HOME%"]);

  await page.click("#remote-source-add");
  await page.selectOption("#source-type", { label: "Nextcloud / ownCloud" });
  await expect(page.locator("#nextcloud_ssl")).toBeChecked();
  await page.fill("#nextcloud_server", "cloud.example.com");
  await page.fill("#nextcloud_username", "jane@example.com");
  await page.fill("#nextcloud_password", "app-password");
  // Without a folder all files are backed up, so there is nothing to warn about
  await page.click("#remote-source-save");
  const names = page.locator(".remote-source-name");
  await expect(names).toHaveText(["Nextcloud / ownCloud: cloud.example.com"]);

  // The stored url opens in the same form again
  await page.click(".remote-source-edit");
  await expect(page.locator("#source-type")).toHaveValue("nextcloud");
  await page.fill("#nextcloud_path", "Photos/2026");
  await page.click("#remote-source-save");
  await expect(names).toHaveText(["Nextcloud / ownCloud: cloud.example.com/Photos/2026"]);

  const sources = await save(page, saved);
  expect(sources).toHaveLength(2);
  expect(sources[1]).toMatch(
    /^@(\/|X:\\)dupl-webdav-[a-z0-9]+\|webdav:\/\/cloud\.example\.com\/remote\.php\/dav\/files\/jane%40example\.com\/Photos\/2026\?/,
  );
  const options = new URLSearchParams(sources[1].split("?").pop());
  expect(Object.fromEntries(options)).toEqual({
    "auth-username": "jane@example.com",
    "auth-password": "app-password",
    "use-ssl": "true",
  });
});

test("ngax keeps a WebDAV source in the WebDAV form", async ({ page }) => {
  const source =
    "@/dupl-webdav-abc123|webdav://dav.example.com:8443/My%20files?auth-username=jane&auth-password=***************";
  const saved = await editSources(page, [source]);

  await expect(page.locator(".remote-source-name")).toHaveText(["WebDAV: dav.example.com/My files"]);
  await page.click(".remote-source-edit");
  await expect(page.locator("#source-type")).toHaveValue("webdav");
  await expect(page.locator("#generic_path")).toHaveValue("My%20files");
  await page.fill("#generic-port", "8444");
  await page.click("#remote-source-save");

  expect(await save(page, saved)).toEqual([source.replace("8443", "8444")]);
});

test("ngax removes a remote source and lists one it has no form for", async ({ page }) => {
  const saved = await editSources(page, [
    "%HOME%",
    "@/dupl-other-abc123|unknownsource://example.com/data?token=secret",
  ]);

  await expect(page.locator(".remote-source-name")).toHaveText([
    "unknownsource: example.com/data",
  ]);
  await expect(page.locator(".remote-source-edit")).toBeHidden();
  await page.click(".remote-source-remove");
  await expect(page.locator(".remote-source-name")).toHaveCount(0);

  expect(await save(page, saved)).toEqual(["%HOME%"]);
});

test("ngax adds a PostgreSQL database as a remote source", async ({ page }) => {
  const saved = await editSources(page, []);

  await page.click("#remote-source-add");
  // The SSL choice of the IMAP form must not end up in the PostgreSQL source
  await page.selectOption("#source-type", { label: "IMAP mailbox" });
  await expect(page.locator("#imap-ssl")).toBeChecked();
  await page.selectOption("#source-type", { label: "PostgreSQL database" });
  await expect(page.locator("#postgresql-sslmode")).toHaveValue("require");
  await expect(page.locator("#postgresql-sslrootcert-content")).toBeHidden();
  await page.fill("#postgresql-host", "db.example.com");
  await page.fill("#postgresql-username", "backup");
  await page.fill("#postgresql-password", "p&ss=1");

  await page.click("#remote-source-save");
  await expect(page.getByText("You must fill in Database")).toBeVisible();
  await page.getByText("OK", { exact: true }).click();

  const certificate = "-----BEGIN CERTIFICATE-----\nMIIB+/=\n-----END CERTIFICATE-----";
  await page.fill("#postgresql-database", "shop");
  await page.selectOption("#postgresql-sslmode", "verify-full");
  await page.fill("#postgresql-sslrootcert-content", certificate);
  await page.click("#remote-source-save");
  await expect(page.locator(".remote-source-name")).toHaveText([
    "PostgreSQL database: db.example.com/shop",
  ]);

  const sources = await save(page, saved);
  expect(sources).toHaveLength(1);
  expect(sources[0]).toMatch(/^@(\/|X:\\)dupl-postgresql-[a-z0-9]+\|postgresql:\/\/\?/);
  const options = new URLSearchParams(sources[0].split("?").pop());
  expect(Object.fromEntries(options)).toEqual({
    "postgresql-host": "db.example.com",
    "postgresql-database": "shop",
    "postgresql-username": "backup",
    "postgresql-password": "p&ss=1",
    "postgresql-sslmode": "verify-full",
    "postgresql-sslrootcert-content": certificate,
  });
});

test("ngax keeps the options of a PostgreSQL source that have no field", async ({ page }) => {
  const url =
    "postgresql://?postgresql-host=db.example.com&postgresql-port=5433&postgresql-database=shop" +
    "&postgresql-username=backup&postgresql-password=***************&postgresql-sslmode=prefer";
  const source = `@/dupl-postgresql-abc123|${url}&postgresql-include-large-objects=true`;
  const saved = await editSources(page, [source]);

  await page.click(".remote-source-edit");
  await expect(page.locator("#postgresql-port")).toHaveValue("5433");
  await expect(page.locator("#postgresql-sslmode")).toHaveValue("prefer");
  await page.fill("#postgresql-database", "blog");
  await page.click("#remote-source-save");

  expect(await save(page, saved)).toEqual([source.replace("database=shop", "database=blog")]);
});

// The source is given by options only. The system info is changed so the test does not
// depend on which client programs or sources the server has
async function offerMysql(page: Page) {
  await page.route("**/api/v1/systeminfo", async (route) => {
    const response = await route.fetch();
    const data = await response.json();
    data.SourceProviderModules = [
      ...data.SourceProviderModules.filter((x: any) => x.Key !== "mysql"),
      { Key: "mysql", DisplayName: "MySQL or MariaDB", Description: "", Options: [] },
    ];
    await route.fulfill({ response, json: data });
  });
}

test("ngax adds a MySQL database as a remote source", async ({ page }) => {
  await offerMysql(page);
  const saved = await editSources(page, []);

  await page.click("#remote-source-add");
  // The SSL choice of the IMAP form must not end up in the MySQL source
  await page.selectOption("#source-type", { label: "IMAP mailbox" });
  await expect(page.locator("#imap-ssl")).toBeChecked();
  await page.selectOption("#source-type", { label: "MySQL or MariaDB" });
  await expect(page.locator("#mysql-sslmode")).toHaveValue("required");
  await expect(page.locator("#mysql-sslca-content")).toBeHidden();
  await page.fill("#mysql-host", "db.example.com");
  await page.fill("#mysql-username", "backup");
  await page.fill("#mysql-password", "p&ss=1");

  await page.click("#remote-source-save");
  await expect(page.getByText("You must fill in Database")).toBeVisible();
  await page.getByText("OK", { exact: true }).click();

  const certificate = "-----BEGIN CERTIFICATE-----\nMIIB+/=\n-----END CERTIFICATE-----";
  await page.fill("#mysql-database", "shop");
  await page.selectOption("#mysql-sslmode", "verify-ca");
  await page.fill("#mysql-sslca-content", certificate);
  await page.click("#remote-source-save");
  await expect(page.locator(".remote-source-name")).toHaveText([
    "MySQL or MariaDB: db.example.com/shop",
  ]);

  const sources = await save(page, saved);
  expect(sources).toHaveLength(1);
  expect(sources[0]).toMatch(/^@(\/|X:\\)dupl-mysql-[a-z0-9]+\|mysql:\/\/\?/);
  const options = new URLSearchParams(sources[0].split("?").pop());
  expect(Object.fromEntries(options)).toEqual({
    "mysql-host": "db.example.com",
    "mysql-database": "shop",
    "mysql-username": "backup",
    "mysql-password": "p&ss=1",
    "mysql-sslmode": "verify-ca",
    "mysql-sslca-content": certificate,
  });
});

test("ngax keeps the options of a MySQL source that have no field", async ({ page }) => {
  await offerMysql(page);
  const url =
    "mysql://?mysql-host=db.example.com&mysql-port=3307&mysql-database=shop&mysql-username=backup" +
    "&mysql-password=***************&mysql-sslmode=disabled";
  const source = `@/dupl-mysql-abc123|${url}&mysql-client-path=%2Fopt%2Fmysql%2Fbin`;
  const saved = await editSources(page, [source]);

  await page.click(".remote-source-edit");
  await expect(page.locator("#mysql-port")).toHaveValue("3307");
  await expect(page.locator("#mysql-sslmode")).toHaveValue("disabled");
  await page.fill("#mysql-database", "blog");
  await page.click("#remote-source-save");

  expect(await save(page, saved)).toEqual([source.replace("database=shop", "database=blog")]);
});
