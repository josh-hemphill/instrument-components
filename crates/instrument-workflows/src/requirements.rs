use crate::{
    state::{err, Shared},
    *,
};
use instrument_api::{catalog::CatalogOperation, Candidate, Endpoint, ExecutionMode};
use instrument_runtime::{DriverRegistry, MatchEvidence, RegistrationSnapshot, Selection};
use std::collections::{BTreeMap, BTreeSet};
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EnvelopeEligibility {
    Eligible,
    Ineligible,
    NotApplicable,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RequirementAvailability {
    Unknown,
    Unavailable,
    HostDeclared,
    EffectiveOpened,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RequirementEvidenceSource {
    DescriptorEnvelope,
    HostDeclaration,
    EffectiveOpened,
    OwnedLifecyclePolicy,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum HostAuthority {
    ExclusiveEndpoint,
    AnalogBackplane,
    UngatedNormalMode,
    DbmCalibration,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum MessageFeature {
    RawBinary,
    StatusByte,
    AddressedDeviceClear,
    WholeOperationScope,
}
#[derive(Debug, Clone)]
pub struct RequirementFinding {
    pub requirement: String,
    pub envelope: EnvelopeEligibility,
    pub availability: RequirementAvailability,
    pub source: RequirementEvidenceSource,
    pub explanation: String,
}
/// None collections mean unknown. Some(empty) means known absent. These are host
/// declarations only, never hidden probes, calibration, or hardware qualification.
/// Missing keys in a nonempty sparse map stay unknown; an explicitly empty map
/// declares that no members are available.
#[derive(Debug, Clone, Default)]
pub struct EndpointFacts {
    pub operations: Option<BTreeMap<CatalogOperation, bool>>,
    pub channels: Option<BTreeSet<u32>>,
    pub modules: Option<BTreeSet<String>>,
    pub authorities: Option<BTreeMap<HostAuthority, bool>>,
    pub message_features: Option<BTreeMap<MessageFeature, bool>>,
    pub max_body_bytes: Option<usize>,
}
fn modules_valid(modules: &BTreeSet<String>) -> bool {
    modules.len() <= 16
        && modules.iter().all(|s| {
            !s.is_empty()
                && s.len() <= 64
                && s.bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-' || b == b'.')
        })
}
fn channels_valid(channels: &BTreeSet<u32>) -> bool {
    channels.len() <= 1024 && !channels.contains(&0)
}
impl EndpointFacts {
    fn validate(&self) -> WorkflowResult<()> {
        if self
            .operations
            .as_ref()
            .is_some_and(|o| o.len() > KNOWN_ROLES.len())
            || self.channels.as_ref().is_some_and(|c| !channels_valid(c))
            || self.modules.as_ref().is_some_and(|m| !modules_valid(m))
            || self.max_body_bytes.is_some_and(|b| b == 0 || b > 16777216)
        {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "host facts exceed finite bounds",
            ));
        }
        Ok(())
    }
}
#[derive(Debug, Clone, Default)]
pub struct RequirementSet {
    pub operations: BTreeSet<CatalogOperation>,
    pub channels: BTreeSet<u32>,
    pub modules: BTreeSet<String>,
    pub authorities: BTreeSet<HostAuthority>,
    pub message_features: BTreeSet<MessageFeature>,
    pub minimum_body_bytes: Option<usize>,
}
pub struct WorkflowRequirements {
    mode: ExecutionMode,
    requirements: RequirementSet,
}
#[derive(Debug, Clone)]
pub struct PreflightReport {
    pub selection: MatchEvidence,
    pub endpoint: Option<Endpoint>,
    pub binding: Option<BindingContext>,
    pub findings: Vec<RequirementFinding>,
}
impl PreflightReport {
    pub fn has_known_failure(&self) -> bool {
        self.findings.iter().any(|f| {
            f.envelope == EnvelopeEligibility::Ineligible
                || f.availability == RequirementAvailability::Unavailable
        })
    }
    pub fn has_unknown(&self) -> bool {
        self.findings
            .iter()
            .any(|f| f.availability == RequirementAvailability::Unknown)
    }
}
impl WorkflowRequirements {
    pub fn new(mode: ExecutionMode, requirements: RequirementSet) -> WorkflowResult<Self> {
        if !channels_valid(&requirements.channels)
            || !modules_valid(&requirements.modules)
            || requirements
                .minimum_body_bytes
                .is_some_and(|b| b == 0 || b > 16777216)
        {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "requirements exceed finite bounds",
            ));
        }
        Ok(Self { mode, requirements })
    }
    /// Pure metadata inspection; never opens or probes the endpoint.
    pub fn inspect(
        &self,
        registry: &DriverRegistry,
        candidate: &Candidate,
        selection: &Selection,
        facts: Option<&EndpointFacts>,
    ) -> WorkflowResult<PreflightReport> {
        let mut report = self.evaluate(&registry.inspect(candidate, selection)?, facts, None)?;
        report.endpoint = Some(candidate.endpoint.clone());
        Ok(report)
    }
    pub fn evaluate_registration(
        &self,
        registration: &RegistrationSnapshot,
        facts: Option<&EndpointFacts>,
    ) -> WorkflowResult<PreflightReport> {
        self.evaluate(registration, facts, None)
    }
    pub fn evaluate_opened(
        &self,
        client: &SyncDeviceClient,
        facts: Option<&EndpointFacts>,
    ) -> WorkflowResult<PreflightReport> {
        let _ = client.snapshot();
        self.evaluate(&client.shared.registration, facts, Some(&client.shared))
    }
    #[cfg(feature = "async")]
    pub fn evaluate_opened_async(
        &self,
        client: &AsyncDeviceClient,
        facts: Option<&EndpointFacts>,
    ) -> WorkflowResult<PreflightReport> {
        let _ = client.snapshot();
        self.evaluate(&client.shared.registration, facts, Some(&client.shared))
    }
    fn evaluate(
        &self,
        registration: &RegistrationSnapshot,
        facts: Option<&EndpointFacts>,
        opened: Option<&Shared>,
    ) -> WorkflowResult<PreflightReport> {
        if let Some(facts) = facts {
            facts.validate()?;
        }
        let mut findings = Vec::new();
        let mode = registration.execution_modes.contains(&self.mode);
        findings.push(RequirementFinding {
            requirement: format!("Mode:{:?}", self.mode),
            envelope: if mode {
                EnvelopeEligibility::Eligible
            } else {
                EnvelopeEligibility::Ineligible
            },
            availability: if !mode {
                RequirementAvailability::Unavailable
            } else if let Some(opened) = opened {
                if opened.binding.mode == self.mode {
                    RequirementAvailability::EffectiveOpened
                } else {
                    RequirementAvailability::Unavailable
                }
            } else {
                RequirementAvailability::Unknown
            },
            source: if opened.is_some() {
                RequirementEvidenceSource::EffectiveOpened
            } else {
                RequirementEvidenceSource::DescriptorEnvelope
            },
            explanation: "registration eligibility does not prove endpoint can open in this mode"
                .into(),
        });
        if let Some(opened) = opened {
            let state = opened.snapshot();
            findings.push(RequirementFinding {
                requirement: "ClientAdmission".into(),
                envelope: EnvelopeEligibility::NotApplicable,
                availability: if state.health == ClientHealth::Idle {
                    RequirementAvailability::EffectiveOpened
                } else {
                    RequirementAvailability::Unavailable
                },
                source: RequirementEvidenceSource::EffectiveOpened,
                explanation: format!(
                    "actual private client is {:?}; host admission only",
                    state.health
                ),
            });
        }
        for &operation in &self.requirements.operations {
            let eligible = registration
                .operations
                .contains(&operation.runtime_operation());
            let allowed = lifecycle_role(operation) != CatalogLifecycleRole::UnsupportedCrossCall;
            let declared = facts.and_then(|f| f.operations.as_ref()).and_then(|o| {
                if o.is_empty() {
                    Some(false)
                } else {
                    o.get(&operation).copied()
                }
            });
            let (availability, source) = if !allowed {
                (
                    RequirementAvailability::Unavailable,
                    RequirementEvidenceSource::OwnedLifecyclePolicy,
                )
            } else if !eligible {
                (
                    RequirementAvailability::Unavailable,
                    RequirementEvidenceSource::DescriptorEnvelope,
                )
            } else if let Some(opened) = opened {
                (
                    if opened.operations.contains(&operation.runtime_operation()) {
                        RequirementAvailability::EffectiveOpened
                    } else {
                        RequirementAvailability::Unavailable
                    },
                    RequirementEvidenceSource::EffectiveOpened,
                )
            } else {
                (
                    match declared {
                        Some(true) => RequirementAvailability::HostDeclared,
                        Some(false) => RequirementAvailability::Unavailable,
                        None => RequirementAvailability::Unknown,
                    },
                    if declared.is_some() {
                        RequirementEvidenceSource::HostDeclaration
                    } else {
                        RequirementEvidenceSource::DescriptorEnvelope
                    },
                )
            };
            findings.push(RequirementFinding{requirement:format!("Operation:{operation:?}"),envelope:if eligible{EnvelopeEligibility::Eligible}else{EnvelopeEligibility::Ineligible},availability,source,explanation:"effective opened operations override declarations; owned lifecycle eligibility and physical qualification remain separate".into()});
        }
        for channel in &self.requirements.channels {
            fact(
                &mut findings,
                format!("Channel:{channel}"),
                facts
                    .and_then(|f| f.channels.as_ref())
                    .map(|c| c.contains(channel)),
            );
        }
        for module in &self.requirements.modules {
            fact(
                &mut findings,
                format!("Module:{module}"),
                facts
                    .and_then(|f| f.modules.as_ref())
                    .map(|m| m.contains(module)),
            );
        }
        for authority in &self.requirements.authorities {
            fact(
                &mut findings,
                format!("Authority:{authority:?}"),
                facts.and_then(|f| f.authorities.as_ref()).and_then(|a| {
                    if a.is_empty() {
                        Some(false)
                    } else {
                        a.get(authority).copied()
                    }
                }),
            );
        }
        for feature in &self.requirements.message_features {
            fact(
                &mut findings,
                format!("MessageFeature:{feature:?}"),
                facts
                    .and_then(|f| f.message_features.as_ref())
                    .and_then(|a| {
                        if a.is_empty() {
                            Some(false)
                        } else {
                            a.get(feature).copied()
                        }
                    }),
            );
        }
        if let Some(bound) = self.requirements.minimum_body_bytes {
            fact(
                &mut findings,
                format!("BodyBytes>={bound}"),
                facts
                    .and_then(|f| f.max_body_bytes)
                    .map(|actual| actual >= bound),
            );
        }
        Ok(PreflightReport {
            selection: registration.evidence.clone(),
            endpoint: opened.map(|c| c.binding.endpoint.clone()),
            binding: opened.map(|c| c.binding.clone()),
            findings,
        })
    }
}
fn fact(findings: &mut Vec<RequirementFinding>, requirement: String, known: Option<bool>) {
    findings.push(RequirementFinding {
        requirement,
        envelope: EnvelopeEligibility::NotApplicable,
        availability: match known {
            Some(true) => RequirementAvailability::HostDeclared,
            Some(false) => RequirementAvailability::Unavailable,
            None => RequirementAvailability::Unknown,
        },
        source: RequirementEvidenceSource::HostDeclaration,
        explanation: "host declaration only; no hidden probe or physical qualification".into(),
    });
}
