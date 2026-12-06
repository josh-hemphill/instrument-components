//! Explicit-profile SCPI interpreter. No vendor registry, generic fallback or implicit discovery.
//! IEEE 488.2 common-command helpers are literals, never sent implicitly.
//! Message IO owns framing: one complete command/query body without a terminator.
//! Implementations must bound responses before allocation, return exactly one full
//! response, and retain no host accesses after native cancellation. A failed/partial
//! message requires explicit host recovery establishing a clean response boundary.
use instrument_api::{catalog::*, *};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::Arc,
};
pub mod coordination;
pub mod eoi;
pub mod procedural;
mod profile;
pub use profile::*;
#[cfg(feature = "async")]
mod asynchronous;
#[cfg(feature = "async")]
pub use asynchronous::*;

/// IEEE Std 488.2 common commands. Helpers are opt-in, not device probing policy.
pub mod ieee4882 {
    pub const IDENTITY: &str = "*IDN?";
    pub const RESET: &str = "*RST";
    pub const COMPLETION: &str = "*OPC?";
    pub const TRIGGER: &str = "*TRG";
}
/// A host's bounded complete-message and out-of-band capabilities. Defaults
/// preserve the existing scalar contract; no capability is inferred by model.
#[derive(Debug, Clone, Copy)]
pub struct MessageCapabilities {
    pub max_body_bytes: usize,
    pub end_of_message: bool,
    pub raw_messages: bool,
    pub status_byte: bool,
    pub addressed_clear: bool,
    pub bounded_queries: bool,
    /// One live session owns each resolved physical device, including aliases.
    pub exclusive_session: bool,
}
impl MessageCapabilities {
    pub fn supports(&self, r: Self) -> bool {
        self.max_body_bytes >= r.max_body_bytes
            && (r.max_body_bytes == 0
                || self.max_body_bytes == r.max_body_bytes
                || self.bounded_queries
                || r.raw_messages)
            && (!r.exclusive_session || self.exclusive_session)
            && (!r.bounded_queries || self.bounded_queries)
            && (!r.end_of_message || self.end_of_message)
            && (!r.raw_messages || self.raw_messages)
            && (!r.status_byte || self.status_byte)
            && (!r.addressed_clear || self.addressed_clear)
    }
}
impl Default for MessageCapabilities {
    fn default() -> Self {
        Self {
            max_body_bytes: 256,
            end_of_message: false,
            raw_messages: false,
            status_byte: false,
            addressed_clear: false,
            bounded_queries: false,
            exclusive_session: false,
        }
    }
}
pub trait InvocationScope {}
pub trait TransactionContext: Send + Sync {
    fn enter(&self) -> Box<dyn InvocationScope>;
}
/// Ownership extends across a whole device transaction. An unfinished drop can
/// quarantine a physical device when any transfer may have occurred. Untouched
/// admission must release safely on drop, without complete/fail notifications.
pub trait TransactionLease: Send {
    fn complete(&mut self) -> Result<()>;
    /// Reject a completed host result before releasing ownership; shared transports quarantine the device.
    fn fail(&mut self) {}
    fn context(&self) -> Option<Arc<dyn TransactionContext>> {
        None
    }
    fn settle(&mut self, duration: std::time::Duration) -> Result<()> {
        std::thread::sleep(duration);
        Ok(())
    }
    #[cfg(feature = "async")]
    fn settle_async(&mut self, duration: std::time::Duration) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            crate::wait(duration).await;
            Ok(())
        })
    }
}
struct ContextFuture<F: std::future::Future> {
    inner: std::pin::Pin<Box<F>>,
    context: Option<Arc<dyn TransactionContext>>,
}
impl<F: std::future::Future> std::future::Future for ContextFuture<F> {
    type Output = F::Output;
    fn poll(
        self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
    ) -> std::task::Poll<Self::Output> {
        let this = self.get_mut();
        let _scope = this.context.as_ref().map(|c| c.enter());
        this.inner.as_mut().poll(cx)
    }
}
/// Restores operation identity on every poll without leaking thread-local state
/// while suspended. Native callers must use this rather than holding an enter
/// guard across an await.
pub fn in_context<F: std::future::Future>(
    context: Option<Arc<dyn TransactionContext>>,
    future: F,
) -> impl std::future::Future<Output = F::Output> {
    ContextFuture {
        inner: Box::pin(future),
        context,
    }
}

fn unsupported_io() -> DriverError {
    error(
        ErrorKind::UnsupportedOperation,
        "host lacks required complete-message capability",
    )
}
pub trait MessageIo: Send {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities::default()
    }
    fn begin_transaction(&mut self, _recovery: bool) -> Result<Option<Box<dyn TransactionLease>>> {
        Ok(None)
    }
    fn query_bounded(&mut self, message: &str, max_bytes: usize) -> Result<String> {
        if max_bytes == 0 || self.capabilities().max_body_bytes > max_bytes {
            return Err(unsupported_io());
        }
        let body = self.query(message)?;
        if body.len() > max_bytes {
            return Err(error(ErrorKind::Parse, "response exceeds operation bound"));
        }
        Ok(body)
    }
    fn query_bytes(&mut self, _message: &str, _max_bytes: usize) -> Result<Vec<u8>> {
        Err(unsupported_io())
    }
    fn read_status_byte(&mut self, _remaining: std::time::Duration) -> Result<u8> {
        Err(unsupported_io())
    }
    /// An addressed device clear, never bus DCL/IFC or a guessed textual command.
    fn device_clear(&mut self) -> Result<()> {
        Err(unsupported_io())
    }

    fn write(&mut self, message: &str) -> Result<()>;
    fn query(&mut self, message: &str) -> Result<String>;
    /// Must restore a clean complete-message boundary, or fail. No default flush/retry.
    fn recover(&mut self) -> Result<()> {
        Err(DriverError::new(
            ErrorKind::SessionNeedsRecovery,
            "host must explicitly resynchronize message IO",
        ))
    }
    fn close(&mut self) -> Result<()>;
}
pub trait Connector: Send + Sync {
    fn open(&self, context: &OpenContext<'_>) -> Result<Box<dyn MessageIo>>;
}
fn error(kind: ErrorKind, text: &str) -> DriverError {
    DriverError::new(kind, text)
}
fn operations(profile: &Profile) -> BTreeSet<Operation> {
    let mut ops = profile.operations();
    for (catalog, basic) in [
        (
            CatalogOperation::DmmMeasureVoltageDc,
            Operation::MeasureVoltageDc,
        ),
        (
            CatalogOperation::DcPowerSupplySetVoltage,
            Operation::SetVoltage,
        ),
        (
            CatalogOperation::DcPowerSupplyReadVoltage,
            Operation::ReadVoltage,
        ),
        (
            CatalogOperation::DcPowerSupplyOutputEnable,
            Operation::OutputEnable,
        ),
        (
            CatalogOperation::DcPowerSupplySetSenseMode,
            Operation::RemoteSense,
        ),
        (CatalogOperation::Reset, Operation::Reset),
        (CatalogOperation::Shutdown, Operation::Shutdown),
    ] {
        if ops.contains(&Operation::Catalog(catalog)) {
            ops.insert(basic);
        }
    }
    ops
}
type ProfileRoutes = BTreeMap<(String, String), Profile>;
fn endpoint_key(endpoint: &Endpoint) -> (String, String) {
    (
        endpoint.scheme.trim().to_ascii_lowercase(),
        endpoint.address.clone(),
    )
}
fn profile_routes(id: &str, profiles: Vec<(Endpoint, Profile)>) -> Result<ProfileRoutes> {
    if profiles.len() > 4096 {
        return Err(error(
            ErrorKind::DriverContractViolation,
            "excessive endpoint profiles",
        ));
    }
    let mut routes = BTreeMap::new();
    for (endpoint, profile) in profiles {
        if endpoint.scheme.trim().is_empty()
            || endpoint.address.is_empty()
            || profile.id() != id
            || routes.insert(endpoint_key(&endpoint), profile).is_some()
        {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "invalid, duplicate, or noncanonical endpoint profile",
            ));
        }
    }
    Ok(routes)
}
fn route_operations(default: &Profile, routes: &ProfileRoutes) -> BTreeSet<Operation> {
    let mut envelope = operations(default);
    for profile in routes.values() {
        envelope.extend(operations(profile));
    }
    envelope
}
fn selected_profile(
    default: &Profile,
    routes: &ProfileRoutes,
    context: &OpenContext<'_>,
) -> Result<Profile> {
    if context.candidate.endpoint.scheme.trim().is_empty()
        || !context.candidate.endpoint.scheme.is_ascii()
        || context.candidate.endpoint.address.trim().is_empty()
    {
        return Err(error(
            ErrorKind::InvalidArgument,
            "Nonempty ASCII scheme and resource address required",
        ));
    }
    let profile = routes
        .get(&endpoint_key(&context.candidate.endpoint))
        .unwrap_or(default);
    if !context.required.is_subset(&operations(profile)) {
        return Err(error(
            ErrorKind::UnsupportedOperation,
            "required capability unavailable for this endpoint",
        ));
    }
    Ok(profile.clone())
}
/// Optional passive operation inspection. Results concern fresh configuration and
/// host declarations only; no connector, mode, physical or future-state proof.
mod inspection;
pub use inspection::{NumericChannelInventory, ScpiFactoryInspection};
fn inspect_profile(
    profile: &Profile,
    declared: MessageCapabilities,
    required: &BTreeSet<Operation>,
) -> Result<BTreeSet<Operation>> {
    if declared.max_body_bytes == 0 || declared.max_body_bytes > 1_000_000 {
        return Err(DriverError::new(
            ErrorKind::UnsupportedOperation,
            "Host response bound outside static engine limit",
        ));
    }
    let selected = operations(profile);
    if !required.is_subset(&selected) {
        return Err(DriverError::new(
            ErrorKind::UnsupportedOperation,
            "Required operation unavailable under declarations",
        ));
    }
    Ok(selected)
}
impl ScpiFactoryInspection for ScpiFactory {
    fn inspect_numeric_channels(
        &self,
        context: &OpenContext<'_>,
        declared: MessageCapabilities,
    ) -> Result<Option<NumericChannelInventory>> {
        self.inspect_operations(context, declared)?;
        selected_profile(&self.profile, &self.routes, context)?
            .channel_ids()
            .map(|channels| NumericChannelInventory::new(channels.iter().copied()))
            .transpose()
    }
    fn inspect_operations(
        &self,
        context: &OpenContext<'_>,
        declared: MessageCapabilities,
    ) -> Result<BTreeSet<Operation>> {
        inspect_profile(
            &selected_profile(&self.profile, &self.routes, context)?,
            declared,
            context.required,
        )
    }
}
#[derive(Clone)]
pub struct ScpiFactory {
    descriptor: DriverDescriptor,
    profile: Profile,
    routes: ProfileRoutes,
    connector: Arc<dyn Connector>,
    #[cfg(feature = "async")]
    native: Option<Arc<dyn AsyncConnector>>,
}
impl ScpiFactory {
    /// Immutable connection-specific data under one canonical factory identity.
    pub fn with_endpoint_profiles(mut self, profiles: Vec<(Endpoint, Profile)>) -> Result<Self> {
        self.routes = profile_routes(self.profile.id(), profiles)?;
        self.descriptor.operations = route_operations(&self.profile, &self.routes);
        Ok(self)
    }

    pub fn with_rules(mut self, rules: Vec<MatchRule>) -> Self {
        self.descriptor.rules = rules;
        self
    }
    #[cfg(feature = "async")]
    pub fn with_native_connector(mut self, connector: Arc<dyn AsyncConnector>) -> Self {
        self.native = Some(connector);
        self
    }

    pub fn new(profile: Profile, scheme: &str, connector: Arc<dyn Connector>) -> Self {
        Self {
            descriptor: DriverDescriptor {
                id: profile.id().into(),
                contract_major: CONTRACT_MAJOR,
                rules: vec![MatchRule::StandardScpi {
                    scheme: scheme.into(),
                }],
                operations: operations(&profile),
            },
            profile,
            routes: BTreeMap::new(),
            connector,
            #[cfg(feature = "async")]
            native: None,
        }
    }
}
impl DriverFactory for ScpiFactory {
    fn descriptor(&self) -> DriverDescriptor {
        self.descriptor.clone()
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        #[cfg(feature = "async")]
        {
            let mut modes: BTreeSet<_> = [ExecutionMode::Sync, ExecutionMode::WorkerAsync]
                .into_iter()
                .collect();
            if self.native.is_some() {
                modes.insert(ExecutionMode::NativeAsync);
            }
            modes
        }
        #[cfg(not(feature = "async"))]
        {
            [ExecutionMode::Sync].into_iter().collect()
        }
    }
    #[cfg(feature = "async")]
    fn open_native<'a>(
        &'a self,
        context: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
        Box::pin(async move {
            let connector = self.native.as_ref().ok_or_else(|| {
                error(
                    ErrorKind::UnsupportedExecutionMode,
                    "native connector not configured",
                )
            })?;
            asynchronous::open_device(
                selected_profile(&self.profile, &self.routes, context)?,
                connector.clone(),
                context,
            )
            .await
        })
    }
    fn open(&self, context: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(ScpiDevice {
            engine: Engine::new(selected_profile(&self.profile, &self.routes, context)?),
            io: self.connector.open(context)?,
            ownership: context.ownership,
            closed: false,
        }))
    }
}
struct ScpiDevice {
    engine: Engine,
    io: Box<dyn MessageIo>,
    ownership: ConnectionOwnership,
    closed: bool,
}
impl ScpiDevice {
    fn execute(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        if self.closed {
            return Err(error(ErrorKind::SessionClosed, "SCPI resource closed"));
        }
        let prepared = self.engine.prepare(&request)?;
        let body_bound = self.io.capabilities().max_body_bytes;
        if body_bound == 0 || body_bound > 1_000_000 {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                "host response bound outside static engine limit",
            ));
        }
        instrument_api::cancellation::check(false)?;
        let mut transaction = self.io.begin_transaction(false)?;
        let context = transaction.as_ref().and_then(|t| t.context());
        let _scope = context.as_ref().map(|c| c.enter());
        let mut value = None;
        let mut preamble = None;
        let mut failures = Vec::new();
        let mut dispatched = false;
        for step in &prepared.steps {
            if let Err(e) = instrument_api::cancellation::check(dispatched) {
                if dispatched {
                    self.engine.invalidate();
                }
                return Err(e);
            }
            dispatched = true;
            instrument_api::cancellation::dispatching();
            let result = if step.response == ResponseRole::Write {
                self.io.write(&step.command)
            } else {
                self.io
                    .query_bounded(&step.command, body_bound)
                    .and_then(|body| {
                        instrument_api::cancellation::check(true)?;
                        response_checked(body)
                    })
                    .and_then(|response| match step.response {
                        ResponseRole::Value => {
                            value = Some(response);
                            Ok(())
                        }
                        ResponseRole::Preamble => {
                            preamble = Some(response);
                            Ok(())
                        }
                        ResponseRole::Completion => completion(&response),
                        _ => unreachable!(),
                    })
            };
            let result = result.and_then(|_| instrument_api::cancellation::check(true));
            if let Err(e) = result {
                self.engine.invalidate();
                if request.operation() != CatalogOperation::Shutdown
                    || matches!(
                        e.kind,
                        ErrorKind::Cancelled | ErrorKind::CancelledBeforeDispatch
                    )
                {
                    return Err(e);
                }
                failures.push(e.to_string());
            }
        }
        if !failures.is_empty() {
            return Err(error(ErrorKind::Shutdown, &failures.join("; ")));
        }
        let result = self.engine.finish(&request, &prepared, value, preamble);
        if result.is_err() {
            self.engine.invalidate();
        }
        if result.is_ok() {
            if let Err(e) = instrument_api::cancellation::check(dispatched) {
                self.engine.invalidate();
                return Err(e);
            }
            if let Some(lease) = transaction.as_mut() {
                if let Err(e) = lease.complete() {
                    self.engine.invalidate();
                    return Err(e);
                }
            }
        }
        if result.is_ok() {
            if let Err(e) = instrument_api::cancellation::check(dispatched) {
                if let Some(lease) = transaction.as_mut() {
                    lease.fail();
                }
                self.engine.invalidate();
                return Err(e);
            }
        }
        result
    }
    fn release(&mut self) -> Result<()> {
        if self.closed {
            return Ok(());
        }
        self.closed = true;
        if self.ownership == ConnectionOwnership::Owned {
            self.io.close()
        } else {
            Ok(())
        }
    }
}
impl Drop for ScpiDevice {
    fn drop(&mut self) {
        let _ = self.release();
    }
}
impl CatalogBackend for ScpiDevice {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        self.execute(request)
    }
}
fn measurement(reply: CatalogReply) -> Result<Measurement> {
    let q = reply.into_quantity()?;
    Ok(Measurement {
        value: q.value,
        status: q.status,
    })
}
impl DmmMeasurement for ScpiDevice {
    fn measure_voltage_dc(&mut self, range: Option<f64>) -> Result<Measurement> {
        measurement(self.execute(CatalogRequest::DmmMeasureVoltageDc { range })?)
    }
}
impl PsuOutput for ScpiDevice {
    fn set_voltage(&mut self, channel: u32, volts: f64) -> Result<()> {
        self.execute(CatalogRequest::DcPowerSupplySetVoltage { channel, volts })?
            .into_unit()
    }
    fn read_voltage(&mut self, channel: u32) -> Result<Measurement> {
        measurement(self.execute(CatalogRequest::DcPowerSupplyReadVoltage { channel })?)
    }
    fn output_enable(&mut self, channel: u32, enabled: bool) -> Result<()> {
        self.execute(CatalogRequest::DcPowerSupplyOutputEnable { channel, enabled })?
            .into_unit()
    }
}
impl RemoteSense for ScpiDevice {
    fn set_mode(&mut self, channel: u32, mode: instrument_api::SenseMode) -> Result<()> {
        let mode = match mode {
            instrument_api::SenseMode::Internal => catalog::SenseMode::Internal,
            instrument_api::SenseMode::External => catalog::SenseMode::External,
        };
        self.execute(CatalogRequest::DcPowerSupplySetSenseMode { channel, mode })?
            .into_unit()
    }
}
impl Reset for ScpiDevice {
    fn reset(&mut self) -> Result<()> {
        self.execute(CatalogRequest::Reset)?.into_unit()
    }
}
impl SafeShutdown for ScpiDevice {
    fn shutdown(&mut self) -> Result<()> {
        self.execute(CatalogRequest::Shutdown)?.into_unit()
    }
}
impl DeviceBackend for ScpiDevice {
    fn operations(&self) -> BTreeSet<Operation> {
        operations(&self.engine.profile)
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        Some(self)
    }
    fn dmm(&mut self) -> Option<&mut dyn DmmMeasurement> {
        Some(self)
    }
    fn psu(&mut self) -> Option<&mut dyn PsuOutput> {
        Some(self)
    }
    fn remote_sense(&mut self) -> Option<&mut dyn RemoteSense> {
        Some(self)
    }
    fn reset(&mut self) -> Option<&mut dyn Reset> {
        Some(self)
    }
    fn shutdown(&mut self) -> Option<&mut dyn SafeShutdown> {
        Some(self)
    }
    fn recover(&mut self) -> Result<()> {
        let mut lease = self.io.begin_transaction(true)?;
        let context = lease.as_ref().and_then(|t| t.context());
        let _scope = context.as_ref().map(|c| c.enter());
        self.engine.invalidate();
        self.io.recover()?;
        if let Some(lease) = lease.as_mut() {
            lease.complete()?;
        }
        Ok(())
    }
    fn close(&mut self) -> Result<()> {
        self.release()
    }
}

#[cfg(feature = "async")]
pub async fn wait(duration: std::time::Duration) {
    futures_timer::Delay::new(duration).await;
}
