use instrument_api::{catalog::CatalogOperation, ErrorKind};
use instrument_scpi::{Plan, PlanChoice, Profile, ResponseRole, Step};
use std::collections::BTreeMap;
#[test]
fn text_plans_cannot_claim_addressed_recovery() {
    for operation in [
        CatalogOperation::DeviceClear,
        CatalogOperation::AbortAndReset,
    ] {
        for choices in [false, true] {
            let mut plan = Plan::new(
                operation,
                vec![Step {
                    command: "*CLS".into(),
                    response: ResponseRole::Write,
                    when: None,
                }],
            );
            if choices {
                plan.choices = vec![PlanChoice {
                    presence: BTreeMap::new(),
                    steps: std::mem::take(&mut plan.steps),
                    tokens: BTreeMap::new(),
                    defaults: BTreeMap::new(),
                    unit: None,
                }];
            }
            assert_eq!(
                Profile::new("synthetic.false-recovery", None, None, vec![plan])
                    .unwrap_err()
                    .kind,
                ErrorKind::DriverContractViolation
            );
        }
    }
}

#[test]
fn static_plans_cannot_fabricate_counts_or_owned_acquisition_state() {
    for (op, command, semantic) in [
        (CatalogOperation::DigitalIoReadByte, "READ {port}", None),
        (
            CatalogOperation::CounterReadTotalizeChannel,
            "READ {channel},{reset_after}",
            Some("reset_after"),
        ),
        (CatalogOperation::OscilloscopeWaitSingle, "WAIT", None),
        (
            CatalogOperation::DmmArmImmediate,
            "ARM {continuous}",
            Some("continuous"),
        ),
    ] {
        let mut plan = Plan::new(
            op,
            vec![Step {
                command: command.into(),
                response: ResponseRole::Write,
                when: None,
            }],
        );
        if let Some(key) = semantic {
            plan.tokens.insert(
                key.into(),
                [("true".into(), "ON".into()), ("false".into(), "OFF".into())].into(),
            );
        }
        assert_eq!(
            Profile::new(
                "synthetic.false-value",
                Some(vec![1]),
                Some(vec![]),
                vec![plan]
            )
            .unwrap_err()
            .kind,
            ErrorKind::DriverContractViolation
        );
    }
}

#[test]
fn acquisition_poll_and_verified_abort_require_procedural_backends() {
    let rejected = [
        (
            CatalogOperation::OscilloscopePollSingle,
            "READY?",
            ResponseRole::Value,
        ),
        (
            CatalogOperation::OscilloscopeAbortAcquisition,
            "STOP",
            ResponseRole::Write,
        ),
    ]
    .map(|(operation, command, response)| {
        let plan = Plan::new(
            operation,
            vec![Step {
                command: command.into(),
                response,
                when: None,
            }],
        );
        Profile::new("synthetic.status", None, None, vec![plan]).is_err()
    });
    assert_eq!(rejected, [true, true]);
}

#[test]
fn pulse_width_requires_a_procedural_backend_even_with_a_value_query() {
    for (choice, mapped) in [(false, false), (false, true), (true, false), (true, true)] {
        let mut plan = Plan::new(
            CatalogOperation::OscilloscopeConfigurePulseWidthTrigger,
            vec![Step {
                command: "setting? {source},{polarity},{condition},{width_seconds},{level_volts},{maximum_error_seconds}".into(),
                response: ResponseRole::Value,
                when: None,
            }],
        );
        if mapped {
            for (key, value) in [
                ("source", "Channel1"),
                ("polarity", "Positive"),
                ("condition", "LongerThan"),
            ] {
                plan.tokens
                    .insert(key.into(), [(value.into(), value.into())].into());
            }
        }
        if choice {
            plan.choices = vec![PlanChoice {
                presence: BTreeMap::new(),
                steps: std::mem::take(&mut plan.steps),
                tokens: std::mem::take(&mut plan.tokens),
                defaults: BTreeMap::new(),
                unit: None,
            }];
        }
        let error = Profile::new("synthetic.static", None, None, vec![plan]).unwrap_err();
        assert_eq!(error.kind, ErrorKind::DriverContractViolation);
        assert!(error.message.contains("procedural backend"));
    }
}
