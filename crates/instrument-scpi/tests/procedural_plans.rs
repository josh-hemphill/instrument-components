use instrument_api::{catalog::*, *};
use instrument_scpi::{
    procedural::{Device, Engine, Step},
    *,
};
use std::{
    collections::BTreeSet,
    sync::{Arc, Mutex},
};
#[derive(Clone, Copy)]
enum Plan {
    Overflow,
    Zero,
    SkippedInvalid,
    Guard,
    MutatingGuard,
    Conditional,
}
struct Subject(Plan, Arc<Mutex<bool>>);
impl Engine for Subject {
    type Check = bool;
    fn operations(&self) -> BTreeSet<Operation> {
        [Operation::Catalog(CatalogOperation::SwitchOpenAll)].into()
    }
    fn prepare(&self, _: &CatalogRequest) -> Result<Vec<Step<bool>>> {
        Ok(match self.0 {
            Plan::Overflow => vec![
                Step::Write("must-not-write".into()),
                Step::Text {
                    message: "record?".into(),
                    check: false,
                    max_bytes: usize::MAX,
                    multiline: false,
                    end_of_message: true,
                },
            ],
            Plan::Zero => vec![
                Step::Write("must-not-write".into()),
                Step::Raw {
                    message: "record?".into(),
                    check: false,
                    max_bytes: 0,
                },
            ],
            Plan::SkippedInvalid => vec![Step::When {
                condition: false,
                step: Box::new(Step::Raw {
                    message: "record?".into(),
                    check: false,
                    max_bytes: usize::MAX,
                }),
            }],
            Plan::Guard => vec![Step::Query("guard?".into(), false)],
            Plan::MutatingGuard => vec![Step::MutatingQuery("act-and-read?".into(), false)],
            Plan::Conditional => vec![
                Step::Query("mode?".into(), true),
                Step::When {
                    condition: true,
                    step: Box::new(Step::Write("selected".into())),
                },
                Step::When {
                    condition: false,
                    step: Box::new(Step::Write("unselected".into())),
                },
            ],
        })
    }
    fn should_run(&self, c: &bool) -> Result<bool> {
        Ok(*self.1.lock().unwrap() == *c)
    }
    fn decode(&self, c: bool, b: &str) -> Result<Option<CatalogReply>> {
        if c {
            *self.1.lock().unwrap() = b == "1";
            Ok(None)
        } else {
            Err(DriverError::new(
                ErrorKind::InvalidArgument,
                "Complete response rejected by semantic guard",
            ))
        }
    }
}
struct Host(Arc<Mutex<Vec<String>>>);
impl MessageIo for Host {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            max_body_bytes: 1_000_000,
            end_of_message: true,
            raw_messages: true,
            bounded_queries: true,
            ..Default::default()
        }
    }
    fn write(&mut self, m: &str) -> Result<()> {
        self.0.lock().unwrap().push(m.into());
        Ok(())
    }
    fn query(&mut self, m: &str) -> Result<String> {
        self.0.lock().unwrap().push(m.into());
        Ok("1".into())
    }
    fn query_bounded(&mut self, m: &str, max: usize) -> Result<String> {
        assert!((1..=1_000_000).contains(&max));
        self.query(m)
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
fn device(plan: Plan) -> (Device<Subject>, Arc<Mutex<Vec<String>>>) {
    let events = Arc::new(Mutex::new(Vec::new()));
    (
        Device::new(
            Subject(plan, Arc::default()),
            Box::new(Host(events.clone())),
            ConnectionOwnership::Owned,
        ),
        events,
    )
}
#[test]
fn invalid_or_skipped_plan_budget_is_rejected_before_dispatch() {
    for p in [Plan::Overflow, Plan::Zero, Plan::SkippedInvalid] {
        let (mut d, events) = device(p);
        assert_eq!(
            d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
            ErrorKind::DriverContractViolation
        );
        assert!(events.lock().unwrap().is_empty());
    }
}
#[test]
fn complete_readonly_guard_keeps_session_usable() {
    let (mut d, events) = device(Plan::Guard);
    for _ in 0..2 {
        assert_eq!(
            d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
            ErrorKind::InvalidArgument
        );
    }
    assert_eq!(events.lock().unwrap().len(), 2);
}
#[test]
fn mutating_query_guard_requires_explicit_recovery() {
    let (mut d, events) = device(Plan::MutatingGuard);
    assert_eq!(
        d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
        ErrorKind::Device
    );
    assert_eq!(
        d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
        ErrorKind::SessionNeedsRecovery
    );
    assert_eq!(events.lock().unwrap().len(), 1);
}
#[test]
fn conditional_children_follow_live_guard_under_one_plan() {
    let (mut d, events) = device(Plan::Conditional);
    d.invoke(CatalogRequest::SwitchOpenAll).unwrap();
    assert_eq!(*events.lock().unwrap(), vec!["mode?", "selected"]);
}
