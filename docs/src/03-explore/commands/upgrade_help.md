# upgrade help

Convert an Angular Help package to a separate MkDocs package for MES 12. Run the command from the project directory so the CLI can read the project name, or pass `--project-name` explicitly.

## Preview and convert

Choose a destination that does not exist, outside the Angular package, under an existing directory. Keep the staging copy outside the repository to avoid discovering two packages with the same ID.

```sh
cmf upgrade help ./Demo.Help --output ../Demo.Help.MkDocs --project-name Demo --dry-run
cmf upgrade help ./Demo.Help --output ../Demo.Help.MkDocs --project-name Demo
```

The preview checks the source, paths and links without creating the package. Both runs report the page and asset counts, excluded files and unresolved links. Missing or ambiguous links remain in the text with a warning. A successful conversion can still require manual fixes.

The converter reads areas with Markdown pages under `projects/*/assets`. It removes area prefixes, converts section pages into `index.md` files, copies assets and updates Markdown links, inline images and HTML references. It preserves external links, query strings and fragments. It protects literal template syntax from the macros and alias plugins. Portal generator files are excluded. Identical copies of the home page within one area share one output file. Conflicting destinations stop conversion.

The new package uses the MES 12 Help template and navigation. It keeps the original package ID, version and custom manifest properties and takes `targetLayer` and `contentToPack` from the template. Angular application code is outside the conversion scope.

## Validate before switching

1. Review warnings against the source portal. Check custom navigation, links, images and rendered diagrams in the new site.
2. In the new package, use a Python virtual environment with the generated `requirements.txt` installed and run `python -m mkdocs build --strict`. Fix any remaining warnings.
3. After upgrading the project to MES 12, replace the original package in version control with the reviewed copy. Keep the original folder name and run `cmf build ./Demo.Help` from the project root.

The command leaves the original package and parent dependencies unchanged. To repeat the conversion, choose a fresh destination.
