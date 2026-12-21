# Contributor docs

The **published** documentation is the MkDocs site in [`docs-site/`](../docs-site/) ([GitHub Pages](https://josh-hemphill.github.io/instrument-components/)).

This folder is contributor planning and the source of truth for:

- [Published Rust API baseline and migration](rust-api-baseline.md)
- [dual-native-plan.md](dual-native-plan.md)
- [parity-checklist.md](parity-checklist.md)
- [capability-matrix.md](capability-matrix.md) — copy into `docs-site/docs/capability-matrix.md` when it changes
- [opentap-consumer.md](opentap-consumer.md) — contributor planning for HardwareTest / OpenTAP (C# pack, all eight instruments; not dual-native). User-facing pack guide: [`docs-site/docs/csharp/opentap.md`](../docs-site/docs/csharp/opentap.md).
- Local containerized CI and `staging` → `latest` PR workflow: [`docs-site/docs/local-ci.md`](../docs-site/docs/local-ci.md) (quickstart also in [`CONTRIBUTING.md`](../CONTRIBUTING.md)).
- architecture / API notes that have not been folded into the site yet

Do not add user-facing how-to pages here that are missing from `docs-site/` — they will diverge. [`opentap-consumer.md`](opentap-consumer.md) is contributor planning, not a product how-to.
