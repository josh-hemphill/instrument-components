//! Emit observations from published drivers, without an explicit driver override.
use instrument_api::{catalog::*, *};
use instrument_runtime::*;
use instrument_testkit::{Script, ScriptStep};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::Arc,
};

const MODELS: [(&str, &str, &str); 6] = [
    ("keithley.2000", "Keithley Instruments", "2000"),
    ("keithley.2602b", "Keithley Instruments", "2602B"),
    ("keithley.dmm6500", "Keithley Instruments", "DMM6500"),
    ("keysight.34410a", "Keysight Technologies", "34410A"),
    ("keysight.34461a", "Keysight Technologies", "34461A"),
    ("keysight.34465a", "Keysight Technologies", "34465A"),
];

fn replay(id: &str, manufacturer: &str, model: &str, failure: bool) -> Result<String> {
    let query = if model == "DMM6500" {
        r#":SENS:FUNC "VOLT:DC";:READ?"#
    } else {
        ":MEAS:VOLT:DC?"
    };
    let response = if failure {
        Err(DriverError::new(ErrorKind::Transport, "injected"))
    } else {
        Ok("3.3".into())
    };
    let script = Arc::new(Script::new([
        ScriptStep::Query(query.into(), response),
        ScriptStep::Close(Ok(())),
    ]));
    let mut factories =
        instrument_driver_keysight::sync_factories(script.clone(), &BTreeMap::new())?;
    factories.extend(instrument_driver_keithley::sync_factories(
        script.clone(),
        &BTreeMap::new(),
    )?);
    assert_eq!(factories.len(), 31);
    let registry = DriverRegistry::new(factories)?;
    let mut candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: "fixture".into(),
        },
        identity: Identity {
            manufacturer: Some("unmatched".into()),
            model: Some(model.into()),
            ..Identity::default()
        },
    };
    let selection = Selection::default();
    assert!(registry.select(&candidate, &selection).is_err());
    candidate.identity.manufacturer = Some(manufacturer.into());
    let decision = registry.select(&candidate, &selection)?;
    assert!(!decision.explicit);
    let selected = decision.driver_id;
    assert_eq!(selected, id);
    assert_eq!((script.opens(), script.events().len()), (0, 0));
    let handle = registry.open(
        &candidate,
        &selection,
        &BTreeSet::new(),
        ExecutionMode::Sync,
        ConnectionOwnership::Owned,
    )?;
    let result = handle.invoke(CatalogRequest::DmmMeasureVoltageDc { range: None });
    handle.close(false)?;
    script.assert_complete()?;
    script.assert_thread_affinity()?;
    assert_eq!((script.opens(), script.closes()), (1, 1));
    let events = script.events();
    assert_eq!(events, [format!("query:{query}"), "close:".into()]);
    let outcome = match result {
        Ok(CatalogReply::Quantity(q)) if !failure => {
            assert_eq!(
                q,
                Quantity {
                    value: 3.3,
                    unit: Unit::Volt,
                    status: MeasurementStatus::Valid
                }
            );
            format!("{} {:?} {:?}", q.value, q.unit, q.status)
        }
        Err(e) if failure && e.kind == ErrorKind::Transport => format!("{:?}", e.kind),
        other => panic!("unexpected {id} result {other:?}"),
    };
    Ok(format!(
        "{selected}\t{manufacturer}\t{model}\t{}\t{}\t{}\t{outcome}\t{}\t{}",
        if failure { "rejection" } else { "positive" },
        script.opens(),
        events[0],
        events[1],
        script.closes()
    ))
}

fn main() -> Result<()> {
    for (id, manufacturer, model) in MODELS {
        for failure in [false, true] {
            println!("{}", replay(id, manufacturer, model, failure)?);
        }
    }
    Ok(())
}

#[test]
fn distinct_dmm6500_command() {
    let row = replay("keithley.dmm6500", "Keithley Instruments", "DMM6500", false).unwrap();
    assert!(row.contains("query::SENS:FUNC \"VOLT:DC\";:READ?\t3.3 Volt Valid"));
}
