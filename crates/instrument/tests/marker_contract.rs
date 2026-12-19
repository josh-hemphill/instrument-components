//! Downstream consumer of the facade, with no direct instrument-api dependency.
use instrument::api::MeasurementStatus;
use instrument::prelude::*;

// Keep the exhaustive match and the validation inputs in lockstep. A new unit
// must break this consumer until its public label and Marker Y policy are reviewed.
macro_rules! unit_contract {
    ($($unit:ident => $symbol:literal),+ $(,)?) => {
        const UNITS: &[Unit] = &[$(Unit::$unit),+];
        fn expected_symbol(unit: instrument::classes::Unit) -> &'static str {
            match unit {
                $(Unit::$unit => $symbol),+
            }
        }
    };
}

unit_contract! {
    Volt => "V", Ampere => "A", Ohm => "Ohm", Celsius => "°C", Kelvin => "K",
    Temperature => "Unknown", Hertz => "Hz", Second => "s", Watt => "W",
    Dbm => "dBm", Count => "Count", Unknown => "Unknown", ConfiguredDmm => "Unknown",
    ConfiguredPower => "Unknown", Percent => "%", PowerLineCycle => "NPLC",
    Division => "div", Dbv => "dBV", SpectrumLogAmplitude => "Unknown",
}

fn reading(unit: Unit, value: f64) -> Quantity {
    Quantity {
        value,
        unit,
        status: MeasurementStatus::Valid,
    }
}

#[test]
fn marker_dimension_and_physical_replies() {
    let request = CatalogRequest::SpectrumAnalyzerMarkerY;
    let operation = CatalogOperation::SpectrumAnalyzerMarkerY;
    assert_eq!(request.operation(), operation);
    let metadata = operation.metadata();
    assert_eq!(metadata.kind, "SpectrumAnalyzer");
    assert!(metadata.parameters.is_empty());
    let expected = (ReplyKind::Quantity, Unit::SpectrumLogAmplitude);
    assert_eq!((metadata.result, metadata.unit), expected);
    assert_eq!(request.result_kind(), expected);

    let reject = |reply: CatalogReply| {
        assert_eq!(
            reply.validate(&request).unwrap_err().kind,
            ErrorKind::DriverContractViolation,
            "{reply:?}"
        );
    };
    for &unit in UNITS {
        assert_eq!(unit.symbol(), expected_symbol(unit), "{unit:?}");
        let reply = CatalogReply::Quantity(reading(unit, -12.25));
        if matches!(unit, Unit::Dbm | Unit::Dbv) {
            reply.validate(&request).unwrap();
            for value in [f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
                reject(CatalogReply::Quantity(reading(unit, value)));
            }
        } else {
            reject(reply);
        }
    }
    reject(CatalogReply::Count(1));
}

struct Marker(Quantity);

impl CatalogExecutor for Marker {
    fn invoke(&self, request: CatalogRequest) -> Result<CatalogReply> {
        assert!(matches!(request, CatalogRequest::SpectrumAnalyzerMarkerY));
        let reply = CatalogReply::Quantity(self.0.clone());
        reply.validate(&request)?;
        Ok(reply)
    }
}

#[cfg(feature = "async")]
impl AsyncCatalogExecutor for Marker {
    fn invoke_async(
        &self,
        request: CatalogRequest,
    ) -> instrument::api::DriverFuture<'_, CatalogReply> {
        Box::pin(async move { self.invoke(request) })
    }
}

#[test]
fn typed_marker_y_preserves_reading() {
    for expected in [reading(Unit::Dbm, -32.5), reading(Unit::Dbv, -9.75)] {
        let executor = Marker(expected.clone());
        assert_eq!(SpectrumAnalyzer(&executor).marker_y().unwrap(), expected);
    }
}

#[cfg(feature = "async")]
#[tokio::test]
async fn async_marker_y_preserves_reading() {
    for expected in [reading(Unit::Dbm, -32.5), reading(Unit::Dbv, -9.75)] {
        let executor = Marker(expected.clone());
        assert_eq!(
            AsyncSpectrumAnalyzer(&executor).marker_y().await.unwrap(),
            expected
        );
    }
}
