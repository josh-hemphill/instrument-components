use crate::clients::CallPolicy;
use crate::{
    budget::Budget,
    state::{clean, err, identity, Authority, Shared},
    *,
};
use instrument_api::{cancellation::CancellationFlag, catalog::*, ErrorKind};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::Arc,
};
/// Finite addressed actions only. No reset, IFC, global/analog-bus clear,
/// arbitrary commands or user action callbacks.
#[derive(Clone)]
pub enum CleanupAction {
    DisableDcOutput { channel: u32 },
    VerifyDcOutputOff { channel: u32 },
    DisableRfOutput,
    VerifyRfOutputOff,
    DisableFunctionOutput,
    OpenChannels(ChannelSelection),
    VerifyChannelOpen { channel: u32 },
}
impl CleanupAction {
    fn request(&self) -> CatalogRequest {
        match self {
            Self::DisableDcOutput { channel } => CatalogRequest::DcPowerSupplyOutputEnable {
                channel: *channel,
                enabled: false,
            },
            Self::VerifyDcOutputOff { channel } => {
                CatalogRequest::DcPowerSupplyOutputStateQuery { channel: *channel }
            }
            Self::DisableRfOutput => {
                CatalogRequest::RfSignalGeneratorOutputEnable { enabled: false }
            }
            Self::VerifyRfOutputOff => CatalogRequest::RfSignalGeneratorOutputStateQuery,
            Self::DisableFunctionOutput => {
                CatalogRequest::FunctionGeneratorOutputEnable { enabled: false }
            }
            Self::OpenChannels(channels) => CatalogRequest::SwitchOpenChannels {
                channels: channels.clone(),
            },
            Self::VerifyChannelOpen { channel } => {
                CatalogRequest::SwitchChannelIsClosed { channel: *channel }
            }
        }
    }
    fn requires_false(&self) -> bool {
        matches!(
            self,
            Self::VerifyDcOutputOff { .. }
                | Self::VerifyRfOutputOff
                | Self::VerifyChannelOpen { .. }
        )
    }
}
#[derive(Clone)]
pub struct CleanupStep {
    id: String,
    client_id: u64,
    action: CleanupAction,
    host_authorized: bool,
    requires_succeeded: Vec<String>,
}
impl CleanupStep {
    pub fn new(
        id: impl Into<String>,
        client_id: u64,
        action: CleanupAction,
        host_authorized: bool,
        requires_succeeded: impl IntoIterator<Item = String>,
    ) -> WorkflowResult<Self> {
        let id = id.into();
        let deps: Vec<_> = requires_succeeded.into_iter().take(65).collect();
        if id.is_empty()
            || id.len() > 64
            || id.bytes().any(|b| !b.is_ascii_graphic())
            || deps.len() > 64
            || deps.iter().collect::<BTreeSet<_>>().len() != deps.len()
        {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "invalid/oversized cleanup identifiers or dependencies",
            ));
        }
        action.request().validate()?;
        Ok(Self {
            id,
            client_id,
            action,
            host_authorized,
            requires_succeeded: deps,
        })
    }
}
pub struct CleanupPlan {
    steps: Vec<CleanupStep>,
}
impl CleanupPlan {
    pub fn new(steps: impl IntoIterator<Item = CleanupStep>) -> WorkflowResult<Self> {
        let steps: Vec<_> = steps.into_iter().take(65).collect();
        let mut preceding = BTreeSet::new();
        if steps.len() > 64 {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "cleanup limited to 64 steps",
            ));
        }
        for s in &steps {
            if s.requires_succeeded.iter().any(|d| !preceding.contains(d))
                || !preceding.insert(s.id.clone())
            {
                return Err(err(
                    WorkflowErrorCode::InvalidPlan,
                    "cleanup dependencies must be unique preceding steps",
                ));
            }
        }
        Ok(Self { steps })
    }
}
/// Binds an existing logical reservation; never adopts a raw runtime handle.
#[derive(Clone, Copy)]
pub enum CleanupParticipant<'a, 'client> {
    Sync(&'a DeviceReservation<'client>),
    #[cfg(feature = "async")]
    Async(&'a AsyncDeviceReservation<'client>),
}
impl CleanupParticipant<'_, '_> {
    fn shared(&self) -> &Arc<Shared> {
        match self {
            Self::Sync(r) => &r.client.shared,
            #[cfg(feature = "async")]
            Self::Async(r) => &r.client.shared,
        }
    }
    fn owner(&self) -> u64 {
        match self {
            Self::Sync(r) => r.owner,
            #[cfg(feature = "async")]
            Self::Async(r) => r.owner,
        }
    }
    fn snapshot(&self) -> ClientSnapshot {
        match self {
            Self::Sync(r) => r.snapshot(),
            #[cfg(feature = "async")]
            Self::Async(r) => r.snapshot(),
        }
    }
    fn invoke<'a>(
        &'a self,
        request: CatalogRequest,
        marker: u64,
        dependencies: &'a [Authority],
        budget: &'a Arc<Budget>,
        stop: &'a CancellationFlag,
    ) -> WorkflowFuture<'a, crate::clients::Outcome> {
        Box::pin(async move {
            match self {
                Self::Sync(r) => {
                    let _scope = instrument_api::cancellation::Scope::enter(Arc::new(|| false));
                    r.client.call(
                        request,
                        Some(r.owner),
                        stop,
                        Some(budget),
                        CallPolicy::Cleanup {
                            marker,
                            dependencies,
                        },
                    )
                }
                #[cfg(feature = "async")]
                Self::Async(r) => {
                    r.client
                        .call(
                            request,
                            Some(r.owner),
                            stop,
                            Some(budget),
                            CallPolicy::Cleanup {
                                marker,
                                dependencies,
                            },
                        )
                        .await
                }
            }
        })
    }
}
struct Lease<'a, 'client> {
    participant: CleanupParticipant<'a, 'client>,
    authority: Authority,
}
impl Drop for Lease<'_, '_> {
    fn drop(&mut self) {
        let mut d = self.authority.shared.lock();
        if let Some(owner) = d
            .owner
            .as_mut()
            .filter(|o| o.id == self.authority.owner && o.sub_owner == Some(self.authority.marker))
        {
            owner.sub_owner = None;
        }
    }
}
fn claim<'a, 'client>(
    participant: CleanupParticipant<'a, 'client>,
    marker: u64,
) -> WorkflowResult<Lease<'a, 'client>> {
    let shared = participant.shared().clone();
    let owner = participant.owner();
    let mut d = shared.lock();
    if d.owner.as_ref().is_none_or(|o| o.id != owner) {
        return Err(err(
            WorkflowErrorCode::InvalidOwner,
            "structurally stale cleanup participant",
        ));
    }
    let blocked = d.closing.is_some()
        || d.quarantined
        || d.active.is_some()
        || !clean(d.backend)
        || d.owner
            .as_ref()
            .is_some_and(|o| o.disposed || o.sub_owner.is_some());
    if !blocked {
        d.owner.as_mut().unwrap().sub_owner = Some(marker);
    }
    drop(d);
    Ok(Lease {
        participant,
        authority: Authority {
            shared,
            owner,
            marker,
            blocked,
        },
    })
}
fn prepare<'a, 'client: 'a>(
    plan: &CleanupPlan,
    participants: impl IntoIterator<Item = CleanupParticipant<'a, 'client>>,
    sync: bool,
) -> WorkflowResult<BTreeMap<u64, Lease<'a, 'client>>> {
    let marker = identity()?;
    let mut indexed = BTreeMap::new();
    for (n, p) in participants.into_iter().enumerate() {
        if n >= 64
            || sync != matches!(p, CleanupParticipant::Sync(_))
            || indexed.insert(p.shared().binding.client_id, p).is_some()
        {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "cleanup needs bounded distinct participants in the selected mode",
            ));
        }
    }
    for step in &plan.steps {
        let target = indexed.get(&step.client_id).ok_or_else(|| {
            err(
                WorkflowErrorCode::InvalidPlan,
                "missing cleanup participant",
            )
        })?;
        let d = target.shared().lock();
        let owner = d
            .owner
            .as_ref()
            .filter(|o| o.id == target.owner())
            .ok_or_else(|| {
                err(
                    WorkflowErrorCode::InvalidOwner,
                    "structurally stale cleanup participant",
                )
            })?;
        if !owner.required.contains(&step.action.request().operation()) {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "cleanup operation not declared by reservation",
            ));
        }
    }
    let ids: BTreeSet<_> = plan.steps.iter().map(|s| s.client_id).collect();
    let mut leases = BTreeMap::new();
    for id in ids {
        leases.insert(id, claim(indexed[&id], marker)?);
    }
    Ok(leases)
}
async fn execute(
    plan: &CleanupPlan,
    leases: BTreeMap<u64, Lease<'_, '_>>,
    options: WorkflowOptions,
    stop: CancellationFlag,
) -> WorkflowResult<Vec<CleanupOutcome>> {
    let budget = Budget::new(options, true)?;
    let mut outcomes = Vec::with_capacity(plan.steps.len());
    let mut completed = BTreeMap::<String, bool>::new();
    let by_id: BTreeMap<_, _> = plan.steps.iter().map(|s| (s.id.clone(), s)).collect();
    for step in &plan.steps {
        let target = &leases[&step.client_id];
        let mut required = BTreeSet::new();
        let mut stack = step.requires_succeeded.clone();
        while let Some(id) = stack.pop() {
            if required.insert(id.clone()) {
                stack.extend(by_id[&id].requires_succeeded.iter().cloned());
            }
        }
        let dependencies: Vec<_> = required
            .iter()
            .map(|id| leases[&by_id[id].client_id].authority.clone())
            .collect();
        let state = target.participant.snapshot();
        let blocked = target.authority.blocked
            || state.call_active
            || matches!(
                state.health,
                ClientHealth::Quarantined | ClientHealth::Closing | ClientHealth::Closed
            )
            || !clean(state.backend)
            || dependencies.iter().any(|a| !a.is_eligible());
        if blocked || !step.host_authorized || required.iter().any(|id| !completed[id]) {
            outcomes.push(CleanupOutcome{step:step.id.clone(),attempted:false,disposition:if blocked{CleanupDisposition::Unknown}else{CleanupDisposition::SkippedUnsafe},failure:Some(err(WorkflowErrorCode::Incomplete,"unsafe/unknown current participant or prerequisite; independent actions continue")),dispatch:None,target_binding:target.authority.shared.binding.clone()});
            completed.insert(step.id.clone(), false);
            continue;
        }
        let mut dispatch = None;
        let mut attempted = false;
        let result = async {
            budget.check(&stop)?;
            attempted = true;
            let mut outcome = target
                .participant
                .invoke(
                    step.action.request(),
                    target.authority.marker,
                    &dependencies,
                    &budget,
                    &stop,
                )
                .await?;
            dispatch = Some(outcome.receipt.clone());
            let reply = outcome.accepted(Some(&budget), &stop)?;
            if step.action.requires_false() && reply.into_boolean()? {
                return Err(err(
                    WorkflowErrorCode::MetadataMismatch,
                    "readback did not confirm off/open; no electrical isolation claim",
                ));
            }
            crate::state::check_authorities(
                &dependencies,
                Some((step.client_id, outcome.permit.call)),
            )?;
            Ok::<_, WorkflowError>(())
        }
        .await;
        let disposition = if let Err(e) = &result {
            if e.code == WorkflowErrorCode::PrerequisiteRevoked {
                if dispatch
                    .as_ref()
                    .is_some_and(|d| d.disposition == DispatchDisposition::Completed)
                {
                    CleanupDisposition::Unknown
                } else {
                    CleanupDisposition::SkippedUnsafe
                }
            } else if e.code == WorkflowErrorCode::Deadline
                || e.driver.as_ref().is_some_and(|e| {
                    matches!(
                        e.kind,
                        ErrorKind::Timeout
                            | ErrorKind::Cancelled
                            | ErrorKind::CancelledBeforeDispatch
                    )
                })
            {
                if attempted {
                    target.authority.shared.quarantine(target.authority.owner);
                }
                CleanupDisposition::Unknown
            } else if target.participant.snapshot().health == ClientHealth::Quarantined {
                CleanupDisposition::Unknown
            } else {
                CleanupDisposition::Failed
            }
        } else {
            CleanupDisposition::Succeeded
        };
        if result
            .as_ref()
            .err()
            .is_some_and(|e| e.code == WorkflowErrorCode::MetadataMismatch)
            && step.action.requires_false()
        {
            for prior in plan
                .steps
                .iter()
                .take_while(|s| s.id != step.id)
                .filter(|s| s.client_id == step.client_id)
            {
                if let Some(valid) = completed.get_mut(&prior.id) {
                    *valid = false;
                }
            }
        }
        completed.insert(step.id.clone(), result.is_ok());
        outcomes.push(CleanupOutcome {
            step: step.id.clone(),
            attempted,
            disposition,
            failure: result.err(),
            dispatch,
            target_binding: target.authority.shared.binding.clone(),
        });
    }
    Ok(outcomes)
}
pub fn run_cleanup<'a, 'client: 'a>(
    plan: &CleanupPlan,
    participants: impl IntoIterator<Item = CleanupParticipant<'a, 'client>>,
    options: WorkflowOptions,
    stop: CancellationFlag,
) -> WorkflowResult<Vec<CleanupOutcome>> {
    let leases = prepare(plan, participants, true)?;
    crate::recipes::run_sync(execute(plan, leases, options, stop))
}
#[cfg(feature = "async")]
pub async fn run_cleanup_async<'a, 'client: 'a>(
    plan: &CleanupPlan,
    participants: impl IntoIterator<Item = CleanupParticipant<'a, 'client>>,
    options: WorkflowOptions,
    stop: CancellationFlag,
) -> WorkflowResult<Vec<CleanupOutcome>> {
    let leases = prepare(plan, participants, false)?;
    execute(plan, leases, options, stop).await
}
