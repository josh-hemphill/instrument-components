"""Adapt the fixture assembly from pinned Keysight validation/composition/validate.py.

Only the producer needs vendor source trees. Ship a single generated app,
then choose its target framework on the consuming runner.
"""

import json
import shutil
import runpy
from produce import version

VENDORS = ["keysight", "keithley", "rigol", "siglent", "tektronix"]
HELPERS_RUST = ["instrument-" + n for n in ("io", "analysis", "workflows")]
HELPERS_DOTNET = ["InstrumentComponents." + n for n in ("IO", "Analysis", "Workflows")]


def stage(sources, out):
    root = sources / "keysight/validation/composition"
    helpers_module = runpy.run_path(str(root / "fixture_staging.py"))
    stage_csharp_program = helpers_module["stage_csharp_program"]
    stage_csharp_helper = helpers_module["stage_csharp_helper"]
    stage_rust_helper = helpers_module["stage_rust_helper"]

    rust = out / "rust"
    dotnet = out / "dotnet"
    (rust / "src").mkdir(parents=True)
    (rust / "generated").mkdir()
    dotnet.mkdir(parents=True)
    shutil.copy2(root / "rust/src/main.rs", rust / "src/main.rs")
    for file in (root / "dotnet").glob("*.cs"):
        shutil.copy2(file, dotnet / file.name)
    for vendor in VENDORS:
        name = vendor.title()
        source = sources / vendor
        text = (
            (source / "validation/rust/src/main.rs")
            .read_text(encoding="utf-8")
            .replace(
                'include!("../../../generated/cases.rs");',
                'include!("../generated/' + vendor + '-cases.rs");',
            )
            .replace(
                "fn main() -> Result<()>", "pub fn package_proof_main() -> Result<()>"
            )
            .replace("crate::", "crate::" + vendor + "::")
        )
        if vendor == "keysight":
            text += '\npub fn composed_additions(io: &Script, native: bool) -> Result<Vec<Arc<dyn DriverFactory>>> { let mut seen=BTreeSet::new(); let mut all=Vec::new(); for case in generated_cases::cases() { let id=case.id.split("|").next().unwrap(); if ["keysight.34401a","keysight.33120a","keysight.53132a","keysight.hp3585b","keysight.34980a","keysight.hp5334a","keysight.hp5334b","keysight.hp3497a","keysight.hp8920a","keysight.hp8920b","keysight.hp8921a"].contains(&id) && seen.insert(id.to_owned()) {all.extend(case_factories(&case,io,native)?);} } assert_eq!(seen.len(),11); for model in [driver::source332x::Model::Agilent33210A,driver::source332x::Model::Agilent33220A] { let f=driver::source332x::Factory::new(model,vec![driver::source332x::Binding {endpoint:instrument_api::Endpoint {scheme:"scpi".into(),address:"fixture".into()},commissioning:driver::source332x::Commissioning::NormalModeOutputProgrammingAuthorized,arbitrary_option_002:false}],Arc::new(io.clone()))?; #[cfg(feature="async")] let f=if native {f.with_native_connector(Arc::new(io.clone()))}else{f}; all.push(Arc::new(f)); } Ok(all) }\n'
        elif vendor == "tektronix":
            text += "\npub fn composed_additions(io: &Script, native: bool) -> Result<Vec<Arc<dyn DriverFactory>>> { Ok(vec![tds_fixture::factory(io,native)?]) }\n"
        (rust / "src" / (vendor + ".rs")).write_text(text, encoding="utf-8")
        shutil.copy2(
            source / "generated/cases.rs", rust / "generated" / (vendor + "-cases.rs")
        )
        extended = source / "generated/extended/cases.rs"
        if extended.exists():
            shutil.copy2(extended, rust / "generated" / (vendor + "-extended-cases.rs"))
        procedure = source / "generated/procedure/cases.rs"
        if procedure.exists():
            shutil.copy2(
                procedure, rust / "generated" / (vendor + "-procedure-cases.rs")
            )
        gaps = source / "generated/gaps/cases.rs"
        if gaps.exists():
            shutil.copy2(gaps, rust / "generated" / (vendor + "-gap-cases.rs"))
        helpers = rust / "src" / vendor
        helpers.mkdir()
        for file in sorted((source / "validation/rust/src").rglob("*.rs")):
            if file.name == "main.rs":
                continue
            target = helpers / file.relative_to(source / "validation/rust/src")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(
                stage_rust_helper(file.read_text(encoding="utf-8"), vendor),
                encoding="utf-8",
            )
        text = stage_csharp_program(
            (source / "validation/dotnet/Program.cs").read_text(encoding="utf-8"),
            vendor,
        )
        (dotnet / (name + "Proof.cs")).write_text(text, encoding="utf-8")
        for file in sorted((source / "validation/dotnet").rglob("*.cs")):
            if file == source / "validation/dotnet/Program.cs" or {"obj", "bin"} & set(
                file.parts
            ):
                continue
            target = dotnet / name / file.relative_to(source / "validation/dotnet")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(
                stage_csharp_helper(file.read_text(encoding="utf-8"), vendor),
                encoding="utf-8",
            )
        (dotnet / (name + "Cases.cs")).write_text(
            (source / "generated/GeneratedCases.cs")
            .read_text(encoding="utf-8")
            .replace("namespace GeneratedDrivers", "namespace Generated" + name),
            encoding="utf-8",
        )
        extended = source / "generated/extended/GeneratedCases.cs"
        if extended.exists():
            (dotnet / (name + "ExtendedCases.cs")).write_text(
                extended.read_text(encoding="utf-8").replace(
                    "namespace ExtendedDrivers", "namespace Extended" + name
                ),
                encoding="utf-8",
            )
        procedure = source / "generated/procedure/GeneratedCases.cs"
        if procedure.exists():
            (dotnet / (name + "ProcedureCases.cs")).write_text(
                procedure.read_text(encoding="utf-8").replace(
                    "namespace ProcedureDrivers", "namespace Procedure" + name
                ),
                encoding="utf-8",
            )
        gaps = source / "generated/gaps/GeneratedCases.cs"
        if gaps.exists():
            (dotnet / (name + "GapCases.cs")).write_text(
                gaps.read_text(encoding="utf-8").replace(
                    "namespace GapDrivers", "namespace Gap" + name
                ),
                encoding="utf-8",
            )
    names = [
        "instrument-components",
        "instrument-api",
        "instrument-runtime",
        "instrument-scpi",
        "instrument-testkit",
        *("instrument-driver-" + vendor for vendor in VENDORS),
        *sorted(HELPERS_RUST),
    ]
    async_features = [
        name + "/async" for name in names if name != "instrument-analysis"
    ] + ["dep:tokio"]
    dependencies = "".join(name + '="=' + version(name) + '"\n' for name in names)
    manifest = f"""[package]
name="all-device-composition"
version="0.0.0"
edition="2021"
publish=false
[workspace]
[dependencies]
{dependencies}tokio={{version="1",features=["rt","macros","time","sync"],optional=true}}
[features]
default=[]
async={json.dumps(async_features)}
[profile.release.package.all-device-composition]
opt-level=0
"""
    (rust / "Cargo.toml").write_text(manifest, encoding="utf-8")
    dotnet_names = [
        "InstrumentComponents",
        "InstrumentComponents.Runtime",
        "InstrumentComponents.TestKit",
        *("InstrumentComponents.Drivers." + vendor.title() for vendor in VENDORS),
        *sorted(HELPERS_DOTNET),
    ]
    references = "".join(
        '<PackageReference Include="' + name + '" Version="[' + version(name) + ']"/>'
        for name in dotnet_names
    )
    template = (sources / "keysight/validation/dotnet/DriverProof.csproj").read_text(
        encoding="utf-8"
    )
    header = template[: template.index("<ItemGroup>")]
    project = (
        header
        + "<PropertyGroup><RestorePackagesWithLockFile>true</RestorePackagesWithLockFile></PropertyGroup>"
        "<ItemGroup>" + references + "</ItemGroup></Project>"
    )
    (dotnet / "Composition.csproj").write_text(project, encoding="utf-8")
