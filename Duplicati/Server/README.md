## Update style sheets

The style sheets of the old UI (ngax) are plain CSS files in `webroot/ngax/styles`, and the browser loads them as they are. `default.css` and `dark.css` are the two themes; both import `variables.css` and `base.css`, and `base.css` imports `fonts.css` and `form.css`. The theme colors are CSS custom properties in the `:root` rules of the theme files and `variables.css`.

We use [Stylelint](https://stylelint.io/) ([stylelint-config-standard](https://www.npmjs.com/package/stylelint-config-standard)) to check them. Before proceeding, please make sure that [npm](https://www.npmjs.com/) is installed on your computer and available on your PATH. For install instruction, check the [official documentation](https://docs.npmjs.com/cli/v9/configuring-npm/install/).

Then, run `npm install --prefix ../../` on the current directory to install the packages, and run the linter:

```
npm run lint:style
```

Run `npm run lint:style-fix` to have Stylelint fix the errors which the linter can fix by itself. See `package.json` on the root directory for the commands behind these scripts.

`font-awesome.min.css` and the files in `webroot/ngax/fonts`, `scripts/angular` and `scripts/libs` that come from npm packages are copied by `npm run build:vendor`. Commit the copied files; a CI check fails when they do not match the packages.
