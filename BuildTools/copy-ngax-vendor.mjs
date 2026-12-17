// Copies the files ngax uses from the npm packages into the ngax folder.
// The release build does not run npm for ngax, so the copies are committed.
// Run with `npm run build:vendor` after changing a version in package.json.
import { copyFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

const modules = "node_modules";
const ngax = "Duplicati/Server/webroot/ngax";

// [file in node_modules, file in ngax]
const files = [
  ["font-awesome/css/font-awesome.min.css", "styles/font-awesome.min.css"],
  ...readdirSync(join(modules, "font-awesome/fonts")).map((f) => [`font-awesome/fonts/${f}`, `fonts/${f}`]),
  ...["angular", "angular-route", "angular-cookies", "angular-sanitize"].flatMap((p) => [
    [`${p}/${p}.min.js`, `scripts/angular/${p}.min.js`],
    [`${p}/${p}.min.js.map`, `scripts/angular/${p}.min.js.map`],
  ]),
  ["angular-gettext/dist/angular-gettext.min.js", "scripts/libs/angular-gettext.min.js"],
  ["clipboard/dist/clipboard.min.js", "scripts/libs/clipboard.min.js"],
  ["ngclipboard/dist/ngclipboard.min.js", "scripts/libs/ngclipboard.min.js"],
  ["moment/min/moment-with-locales.min.js", "scripts/libs/moment-with-locales.min.js"],
  ["moment/min/moment-with-locales.min.js.map", "scripts/libs/moment-with-locales.min.js.map"],
  ["zxcvbn/dist/zxcvbn.js", "scripts/libs/zxcvbn.js"],
  ["zxcvbn/dist/zxcvbn.js.map", "scripts/libs/zxcvbn.js.map"],
];

for (const [from, to] of files) copyFileSync(join(modules, from), join(ngax, to));
