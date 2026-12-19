# upgrade help

Convert an Angular Help package to a separate MkDocs package for MES 12. The CLI checks the source format independently of the MES version.

## Existing MkDocs sites

For an existing MkDocs Help package or standalone portal, both normal and `--dry-run` invocations exit successfully (code `0`) and print the following message.

> This Help package already uses MkDocs. No conversion is required.

No project name or output path is required in this case. The command leaves the source and any supplied destination untouched.

```sh
cmf upgrade help ./DocumentationPortal
```

The CLI looks for `mkdocs.yml` or `mkdocs.yaml`, a top-level `site_name` and at least one Markdown page in `docs/` or the local directory specified by `docs_dir`. Use simple values for these settings. This check does not run MkDocs or validate the site build. A package manifest, if present, must identify a Help package. Incomplete sites and directories containing both MkDocs configuration and Angular Help assets return an error.

## Preview and convert

Angular conversion requires `--output`. Run the command from the project directory so the CLI can read the project name, or pass `--project-name` explicitly. Choose a destination that does not exist, outside the Angular package, under an existing directory. Use physical paths without symbolic links for both the source and destination. Keep the staging copy outside the repository to avoid discovering two packages with the same ID.

```sh
cmf upgrade help ./Demo.Help --output ../Demo.Help.MkDocs --project-name Demo --dry-run
cmf upgrade help ./Demo.Help --output ../Demo.Help.MkDocs --project-name Demo
```

The preview checks the source, paths and links without creating the package. Both runs report the page and asset counts, excluded files and unresolved links. Missing or ambiguous links remain in the text with a warning. A successful conversion can still require manual fixes.

The converter reads `projects/*/assets`, including areas containing only shared resources. The package must contain at least one Markdown page. It removes area and package prefixes, maps section pages to `index.md` and copies assets. It excludes portal generator files, including the release notes package template. If the preview reports a named template without a generated page, run `cmf build help generateBasedOnTemplates` in a working copy of the Angular Help package, review the generated Markdown and repeat the preview. If the package has no home page, review the sample content in the generated project index.

Relative links are resolved against the current directory first and then the area's assets directory. Portal links with an explicit area or section must match that scope. A short ID can match a unique page within the current area. The converter recognizes numeric sorting prefixes and the `-feat` suffix. Unresolved references require manual review, even if a page with the same name exists in another section.

Markdown links and reference definitions point to source files. Raw HTML links use the published directory URLs of the MES 12 template, including the special handling of `README.md` and `index.md`. External links, MES administration routes, query strings and fragments are preserved. Literal template syntax is protected from the macros and alias plugins. The preview checks for conflicts in both the converted files and the published URLs.

When a generated landing page and a separate `index.md` exist, the generated page becomes `index.md` and the separate page is saved as `legacy-index.md` in the same section. Review both pages before publishing. Identical home pages in the same area share one file. Other collisions, including an existing `legacy-index.md` at the required destination, stop conversion before writing.

The new package uses the MES 12 Help template and navigation. It keeps the original package ID, version and custom manifest properties and takes `targetLayer` and `contentToPack` from the template. Angular application code is outside the conversion scope.

## Validate before switching

1. Review warnings against the source portal. Check custom navigation, links, images and rendered diagrams in the new site.
2. In the new package, use a Python virtual environment with the generated `requirements.txt` installed and run `python -m mkdocs build --strict`. Fix any remaining warnings.
3. After upgrading the project to MES 12, replace the original package in version control with the reviewed copy. Keep the original folder name and run `cmf build ./Demo.Help` from the project root.

The command leaves the original package and parent dependencies unchanged. To repeat the conversion, choose a fresh destination.
