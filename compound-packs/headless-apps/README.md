# Rules for apps built on Headless

Rules an application holds its own code to when it uses Headless and the wrong call still compiles. Planning and review agents that read [Compound Packs](https://github.com/EveryInc/compound-engineering-plugin/blob/main/docs/guides/packs.md) load the rules that match a change and cite them.

Each rule is a short instruction. The guide it links to in `docs/llms` owns the full behavior, so when the two disagree, follow the guide and fix the rule.

## Use it

Declare the pack in the application's pack configuration, and set `ref` to the tag of the Headless version the application installs. The rules and the guides they link to then describe that version.
The key that holds the list depends on the tool; this example uses `packs`.

```yaml
packs:
  - source: https://github.com/xshaheen/headless-framework
    ref: <installed Headless version>
    path: compound-packs
    pack: headless-apps
```

Change `ref` in the same commit that upgrades the packages. Releases before the first one that contains this folder have no pack.
