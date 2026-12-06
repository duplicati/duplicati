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

// Opens backup 42 with the given destination in the editor, and returns the
// backup that the editor saves
async function editDestination(page: Page, targetUrl: string) {
  await page.route("**/api/v1/backup/42", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    const response = await route.fetch({
      url: route.request().url().replace("/backup/42", "/backupdefaults"),
    });
    const data = await response.json();
    data.Backup.ID = "42";
    data.Backup.Name = "S3 backup";
    data.Backup.TargetURL = targetUrl;
    data.Backup.Sources = ["%HOME%"];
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
  await page.click("button.step2");
  return saved;
}

async function save(page: Page, saved: { backup: any }) {
  await page.click("button.step5");
  await page.click("#save");
  await expect.poll(() => saved.backup, { timeout: 15000 }).not.toBeNull();
  return new URL(saved.backup.TargetURL.replace(/^s3:/, "http:"));
}

test.beforeEach(async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page);
});

// The Minio client was removed from the S3 destination (#8153), so the server always
// uses the AWS client. The editor no longer offers a choice, and a client saved
// with the destination is not written back. The Minio client listed with the v2 API,
// which the server keeps for a saved --s3-client=minio, so the editor keeps it as an
// option of its own. The bucket names start with the access ID, so the editor does not
// offer to prepend it
test("ngax offers no S3 client and drops a saved one", async ({ page }) => {
  for (const [client, listApi] of [["minio", "v2"], ["aws", null]]) {
    await page.unrouteAll();
    const saved = await editDestination(
      page,
      `s3://key-id-bucket/backups?s3-server-name=s3.example.com&s3-client=${client}&auth-username=key-id&auth-password=secret`,
    );

    await expect(page.locator("#type")).toHaveValue("s3");
    await expect(page.locator("#s3_server_custom")).toHaveValue("s3.example.com");
    await expect(page.locator("#s3_client")).toHaveCount(0);

    const url = await save(page, saved);
    expect(url.hostname).toBe("key-id-bucket");
    expect(url.pathname).toBe("/backups");
    expect(url.searchParams.get("s3-server-name")).toBe("s3.example.com");
    expect(url.searchParams.has("s3-client")).toBe(false);
    expect(url.searchParams.get("s3-list-api-version")).toBe(listApi);
  }
});

test("ngax keeps a list API version that was set with the Minio client", async ({ page }) => {
  const saved = await editDestination(
    page,
    "s3://key-id-bucket/backups?s3-server-name=s3.example.com&s3-client=minio&s3-list-api-version=v1&auth-username=key-id&auth-password=secret",
  );

  const url = await save(page, saved);
  expect(url.searchParams.has("s3-client")).toBe(false);
  expect(url.searchParams.getAll("s3-list-api-version")).toEqual(["v1"]);
});

test("ngax writes no S3 client for a new S3 destination", async ({ page }) => {
  const saved = await editDestination(page, "file://C:\\backups");

  await page.selectOption("#type", "s3");
  await expect(page.locator("#s3_client")).toHaveCount(0);
  await page.fill("#s3_bucket", "key-id-bucket");
  await page.fill("#s3_username", "key-id");
  await page.fill("#s3_password", "secret");

  const url = await save(page, saved);
  expect(url.hostname).toBe("key-id-bucket");
  expect(url.searchParams.has("s3-client")).toBe(false);
});
