# Headless management benchmarks

Measures the warm read every request makes through the three management modules, with every value in the in-memory
cache, so the store's repository is never called:

- `PermissionCheckBenchmarks`: one permission check, and a check of twenty permissions at once, for a user with two
  roles. `Outcome` picks what the cache holds: a grant from one role, or that grant plus a denial from the user.
- `SettingReadBenchmarks`: one setting read through the user, tenant, global, and default providers. The value is set at
  the first provider or only at the last, `ReadOwn` names the user provider and turns fallback off, `ReadScoped` reads
  a setting whose scope excludes the user, and `ReadTyped` reads the value through its key type.
- `FeatureReadBenchmarks`: one feature read through the tenant and default providers, in the same shapes, typed and
  through `IsEnabledAsync`.

```bash
make bench BENCH_AREA=Management BENCH_FILTER='*'
make bench-compare BENCH_AREA=Management BENCH_FILTER='*' BASE=origin/main
```

Read `Allocated` first: these paths do no I/O, so what they allocate is what they add to every request.
