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
