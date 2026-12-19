//! A published driver independently generates the request, without a VISA library.
use instrument_api::{catalog::*, *};
use instrument_driver_keithley as driver;
use instrument_runtime::*;
use instrument_testkit::Script;
use std::{collections::BTreeMap, sync::Arc};

#[test]
fn measure_voltage() -> Result<()> {
    let (_, steps) = instrument_mock::parse(include_bytes!("../fixtures/keithley.json")).unwrap();
    let script = Script::new(steps);
    let registry = DriverRegistry::new(driver::sync_factories(
        Arc::new(script.clone()),
        &BTreeMap::new(),
    )?)?;
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: "fixture".into(),
        },
        identity: Identity::default(),
    };
    let selection = Selection {
        driver_id: Some("keithley.2000".into()),
        ..Default::default()
    };
    let meter = registry.open(
        &candidate,
        &selection,
        &Default::default(),
        ExecutionMode::Sync,
        ConnectionOwnership::Owned,
    )?;
    let reading = meter.invoke(CatalogRequest::DmmMeasureVoltageDc { range: None })?;
    meter.close(false)?;
    assert_eq!(
        reading,
        CatalogReply::Quantity(Quantity {
            value: 3.3,
            unit: Unit::Volt,
            status: MeasurementStatus::Valid
        })
    );
    assert_eq!(script.events(), ["query::MEAS:VOLT:DC?", "close:"]);
    assert_eq!((script.opens(), script.closes()), (1, 1));
    script.assert_thread_affinity()?;
    script.assert_complete()
}
