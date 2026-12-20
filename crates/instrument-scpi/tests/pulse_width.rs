//! Synthetic settings and readbacks only. No instrument protocol is modeled.
use instrument_api::{cancellation::CancellationFlag, catalog::*, *};
use instrument_scpi::{
    procedural::{self, Device, Engine, Step},
    MessageCapabilities, MessageIo,
};
use std::{
    collections::BTreeSet,
    sync::{Arc, Mutex},
};

fn request(width_seconds: f64, level_volts: f64, maximum_error_seconds: f64) -> CatalogRequest {
    CatalogRequest::OscilloscopeConfigurePulseWidthTrigger {
        source: PulseTriggerSource::Channel1,
        polarity: PulsePolarity::Positive,
        condition: PulseWidthCondition::LongerThan,
        width_seconds,
        level_volts,
        maximum_error_seconds,
    }
}

fn seconds(value: f64) -> Quantity {
    Quantity {
        value,
        unit: Unit::Second,
        status: MeasurementStatus::Valid,
    }
}

#[test]
fn pulse_width_readback_is_positive_valid_seconds_with_inclusive_tolerance() {
    let exact = request(1., -0.5, 0.);
    let bounded = request(1., -0.5, 0.25);
    let loose = request(1., -0.5, 3.);
    let decimal_edge = request(0.010, 0.5, 0.001);
    CatalogReply::Quantity(seconds(0.011))
        .validate(&decimal_edge)
        .unwrap();
    for (r, v) in [(&exact, 1.), (&bounded, 0.75), (&bounded, 1.25)] {
        CatalogReply::Quantity(seconds(v)).validate(r).unwrap();
    }
    for (r, actual) in [
        (&decimal_edge, seconds(0.009)), // Binary64 difference exceeds 0.001.
        (&exact, seconds(f64::from_bits(1_f64.to_bits() + 1))),
        (&bounded, seconds(f64::from_bits(0.75_f64.to_bits() - 1))),
        (&bounded, seconds(f64::from_bits(1.25_f64.to_bits() + 1))),
        (&loose, seconds(0.)),
        (&loose, seconds(-1.)),
        (&loose, seconds(f64::NAN)),
        (&loose, seconds(f64::INFINITY)),
        (
            &exact,
            Quantity {
                unit: Unit::Volt,
                ..seconds(1.)
            },
        ),
        (
            &exact,
            Quantity {
                status: MeasurementStatus::Overload,
                ..seconds(1.)
            },
        ),
    ] {
        assert_eq!(
            CatalogReply::Quantity(actual.clone())
                .validate(r)
                .unwrap_err()
                .kind,
            ErrorKind::DriverContractViolation,
            "{actual:?}"
        );
    }
    assert_eq!(
        CatalogReply::Boolean(true)
            .validate(&exact)
            .unwrap_err()
            .kind,
        ErrorKind::DriverContractViolation
    );
}

type Events = Arc<Mutex<Vec<String>>>;

fn exclusive() -> MessageCapabilities {
    MessageCapabilities {
        exclusive_session: true,
        ..Default::default()
    }
}

struct HeaderEngine {
    stop: CancellationFlag,
    events: Events,
}
impl Engine for HeaderEngine {
    type Check = &'static str;
    fn operations(&self) -> BTreeSet<Operation> {
        [CatalogOperation::OscilloscopeConfigurePulseWidthTrigger.runtime_operation()].into()
    }
    fn requirements(&self, _: CatalogOperation) -> MessageCapabilities {
        exclusive()
    }
    fn prepare(&self, r: &CatalogRequest) -> Result<Vec<Step<Self::Check>>> {
        if *r != request(0.010, 0.5, 0.) {
            return Err(DriverError::new(
                ErrorKind::UnsupportedOperation,
                "fixture only supports the header",
            ));
        }
        Ok(vec![
            Step::Query("input?".into(), "ready"),
            Step::Write("select header".into()),
            Step::Query(
                "settings?".into(),
                "Pulse Normal Channel1 Positive LongerThan 0.5",
            ),
            Step::Query("width?".into(), "width"),
            Step::Query("status?".into(), "ok"),
        ])
    }
    fn decode(&self, expected: Self::Check, body: &str) -> Result<Option<CatalogReply>> {
        if expected == "width" {
            if body == "missing" {
                return Ok(None);
            }
            let value = body
                .parse()
                .map_err(|_| DriverError::new(ErrorKind::Parse, "width"))?;
            return Ok(Some(CatalogReply::Quantity(seconds(value))));
        }
        if expected == "ok" && body == "cancel" {
            self.stop.cancel();
        } else if expected != body {
            return Err(DriverError::new(ErrorKind::Device, "verification failed"));
        }
        Ok(None)
    }
    fn commit(&mut self, _: &CatalogRequest) {
        self.events.lock().unwrap().push("commit".into());
    }
}

struct Host {
    row: [&'static str; 4],
    events: Events,
}
impl MessageIo for Host {
    fn capabilities(&self) -> MessageCapabilities {
        exclusive()
    }
    fn write(&mut self, message: &str) -> Result<()> {
        self.events.lock().unwrap().push(message.to_owned());
        Ok(())
    }
    fn query(&mut self, message: &str) -> Result<String> {
        self.events.lock().unwrap().push(message.to_owned());
        let value = match message {
            "input?" => "ready",
            "settings?" => self.row[0],
            "width?" => self.row[1],
            "status?" => self.row[2],
            _ => panic!("unexpected query"),
        };
        if value == "timeout" {
            return Err(DriverError::new(ErrorKind::Timeout, "injected"));
        }
        Ok(value.to_owned())
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
#[cfg(feature = "async")]
impl instrument_scpi::AsyncMessageIo for Host {
    fn capabilities(&self) -> MessageCapabilities {
        exclusive()
    }
    fn write<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move { MessageIo::write(self, m) })
    }
    fn query<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move { MessageIo::query(self, m) })
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
fn transcripts() -> impl Iterator<Item = [&'static str; 4]> {
    include_str!("data/pulse-width.tsv")
        .lines()
        .skip(1)
        .map(|line| line.split('\t').collect::<Vec<_>>().try_into().unwrap())
}

fn assert_transcript(row: [&str; 4], events: &Events, result: Result<CatalogReply>) {
    let [_, width, status, outcome] = row;
    let mut expected = vec!["input?", "select header", "settings?"];
    if width != "-" {
        expected.push("width?");
    }
    if status != "-" {
        expected.push("status?");
    }
    if outcome == "Valid" {
        expected.push("commit");
        assert_eq!(result.unwrap(), CatalogReply::Quantity(seconds(0.010)));
    } else {
        assert_eq!(
            format!("{:?}", result.unwrap_err().kind),
            outcome,
            "{row:?}"
        );
    }
    assert_eq!(*events.lock().unwrap(), expected, "{row:?}");
}

#[test]
fn pulse_width_inspection_and_local_refusals_send_nothing() {
    let events = Events::default();
    let engine = HeaderEngine {
        events: events.clone(),
        stop: CancellationFlag::default(),
    };
    let required = engine.operations();
    assert_eq!(
        procedural::inspect_operations(&engine, exclusive(), &required).unwrap(),
        required
    );
    assert_eq!(
        procedural::inspect_operations(&engine, Default::default(), &required)
            .unwrap_err()
            .kind,
        ErrorKind::UnsupportedOperation
    );
    let host = Host {
        events: events.clone(),
        row: transcripts().next().unwrap(),
    };
    let mut device = Device::new(engine, Box::new(host), ConnectionOwnership::Owned);
    for invalid in [
        request(0., 0., 0.),
        request(-1., 0., 0.),
        request(f64::INFINITY, 0., 0.),
        request(1., f64::NAN, 0.),
        request(1., 0., -1.),
        request(1., 0., f64::INFINITY),
    ] {
        assert_eq!(
            device.invoke(invalid).unwrap_err().kind,
            ErrorKind::InvalidArgument
        );
    }
    let mut other = request(0.010, 0.5, 0.);
    if let CatalogRequest::OscilloscopeConfigurePulseWidthTrigger { condition, .. } = &mut other {
        *condition = PulseWidthCondition::Equal;
    }
    assert_eq!(
        device.invoke(other).unwrap_err().kind,
        ErrorKind::UnsupportedOperation
    );
    assert!(events.lock().unwrap().is_empty());
}

#[test]
fn pulse_width_procedural_transcripts() {
    for row in transcripts() {
        let events = Events::default();
        let stop = CancellationFlag::default();
        let engine = HeaderEngine {
            events: events.clone(),
            stop: stop.clone(),
        };
        let host = Host {
            row,
            events: events.clone(),
        };
        let mut device = Device::new(engine, Box::new(host), ConnectionOwnership::Owned);
        let r = request(0.010, 0.5, 0.);
        let result = {
            let _scope = stop.enter();
            device.invoke(r.clone())
        };
        if result.is_err() {
            assert_eq!(
                device.invoke(r).unwrap_err().kind,
                ErrorKind::SessionNeedsRecovery
            );
        }
        assert_transcript(row, &events, result);
    }
}

#[cfg(feature = "async")]
#[tokio::test(flavor = "current_thread")]
async fn pulse_width_native_procedural_transcripts() {
    for row in transcripts() {
        let events = Events::default();
        let stop = CancellationFlag::default();
        let engine = HeaderEngine {
            events: events.clone(),
            stop: stop.clone(),
        };
        let host = Host {
            row,
            events: events.clone(),
        };
        let mut device =
            procedural::AsyncDevice::new(engine, Box::new(host), ConnectionOwnership::Owned);
        let r = request(0.010, 0.5, 0.);
        let mut future = device.invoke_async(r.clone());
        let result = std::future::poll_fn(|cx| {
            let _scope = stop.enter();
            future.as_mut().poll(cx)
        })
        .await;
        drop(future);
        if result.is_err() {
            assert_eq!(
                device.invoke_async(r).await.unwrap_err().kind,
                ErrorKind::SessionNeedsRecovery
            );
        }
        assert_transcript(row, &events, result);
    }
}
