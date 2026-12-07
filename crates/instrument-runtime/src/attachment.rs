use super::*;
use std::{cell::RefCell, marker::PhantomData, rc::Rc, sync::OnceLock};

/// Optional synchronous host bookkeeping at actual Worker actor admission.
/// Register each provisional obligation before performing later fallible work.
pub trait CatalogInvocationAttachment: Send + Sync {
    fn enter(
        &self,
        frame: &CatalogInvocationFrame,
        registrar: &mut CatalogInvocationRegistrar,
    ) -> Result<()>;
}

/// A one-way host admission witness. It does not confer hardware authority.
#[derive(Clone, Default)]
pub struct CatalogInvocationFence(Arc<AtomicBool>);

impl CatalogInvocationFence {
    pub fn revoke(&self) {
        self.0.store(true, Ordering::Release);
    }

    pub fn is_revoked(&self) -> bool {
        self.0.load(Ordering::Acquire)
    }
}

/// Exact immutable request identity and session of one runtime invocation.
#[derive(Clone)]
pub struct CatalogInvocationFrame(Arc<Frame>);

struct Frame {
    session: u64,
    submitted: CatalogRequest,
    actual: OnceLock<CatalogRequest>,
    state: AtomicU8,
}

thread_local! {
    static CURRENT: RefCell<Option<CatalogInvocationFrame>> = const { RefCell::new(None) };
}

impl CatalogInvocationFrame {
    pub(crate) fn new(session: u64, submitted: CatalogRequest) -> Self {
        Self(Arc::new(Frame {
            session,
            submitted,
            actual: OnceLock::new(),
            state: AtomicU8::new(0),
        }))
    }

    pub fn session(&self) -> u64 {
        self.0.session
    }

    pub fn submitted_request(&self) -> &CatalogRequest {
        &self.0.submitted
    }

    pub fn actual_request(&self) -> Option<&CatalogRequest> {
        if self.0.state.load(Ordering::Acquire) == 0 {
            return None;
        }
        self.0.actual.get()
    }

    pub fn is_active(&self) -> bool {
        self.0.state.load(Ordering::Acquire) == 1
    }

    pub fn same_invocation(&self, other: &Self) -> bool {
        Arc::ptr_eq(&self.0, &other.0)
    }

    /// Only the owning synchronous provider thread can obtain its active frame.
    pub fn current() -> Option<Self> {
        CURRENT
            .try_with(|slot| {
                slot.borrow()
                    .as_ref()
                    .filter(|frame| frame.is_active())
                    .cloned()
            })
            .ok()
            .flatten()
    }

    pub(crate) fn commit(&self, request: CatalogRequest) {
        self.0
            .actual
            .set(request)
            .expect("worker frame commits once");
        self.0.state.store(1, Ordering::Release);
    }

    pub(crate) fn revoke(&self) {
        self.0.state.store(2, Ordering::Release);
    }

    pub(crate) fn enter_provider(&self) -> AmbientScope {
        AmbientScope::new(Some(self.clone()))
    }
}

pub(crate) struct AmbientScope {
    previous: Option<CatalogInvocationFrame>,
    active: Option<CatalogInvocationFrame>,
    _thread_bound: PhantomData<Rc<()>>,
}

impl AmbientScope {
    fn new(active: Option<CatalogInvocationFrame>) -> Self {
        let previous = CURRENT
            .try_with(|slot| slot.replace(active.clone()))
            .ok()
            .flatten();
        Self {
            previous,
            active,
            _thread_bound: PhantomData,
        }
    }

    pub(crate) fn shadow() -> Self {
        Self::new(None)
    }
}

impl Drop for AmbientScope {
    fn drop(&mut self) {
        if let Some(active) = &self.active {
            active.revoke();
        }
        let _ = CURRENT.try_with(|slot| slot.replace(self.previous.take()));
    }
}

type Obligation = Box<dyn FnMut() -> Result<()> + Send>;

/// Holds synchronous host obligations through actual provider settlement.
#[derive(Default)]
pub struct CatalogInvocationRegistrar {
    obligations: Vec<Obligation>,
    pub(crate) fence: Option<CatalogInvocationFence>,
}

impl CatalogInvocationRegistrar {
    /// Register synchronous cleanup before further fallible bookkeeping. Cleanup
    /// runs under an inactive frame and must join any work it actually owns.
    pub fn register(&mut self, cleanup: impl FnMut() -> Result<()> + Send + 'static) {
        self.obligations.push(Box::new(cleanup));
    }

    /// Bind a host fence for a final bounded local check. Each entry binds once.
    pub fn require_live(&mut self, fence: CatalogInvocationFence) -> Result<()> {
        if self.fence.is_some() {
            return Err(error(
                ErrorKind::InvalidArgument,
                "attachment may bind one admission fence",
            ));
        }
        self.fence = Some(fence);
        Ok(())
    }

    pub(crate) fn retire(&mut self, outcome: &mut Option<DriverError>) {
        while let Some(mut cleanup) = self.obligations.pop() {
            record_failure(
                outcome,
                catch_provider_panic(&mut cleanup, "attachment cleanup panicked")
                    .and_then(|result| result),
            );
            record_failure(
                outcome,
                catch_provider_panic(
                    || drop(cleanup),
                    "attachment obligation destructor panicked",
                ),
            );
        }
    }
}

pub(crate) struct OwnedAttachment(Option<Box<dyn CatalogInvocationAttachment>>);

impl OwnedAttachment {
    pub(crate) fn new(policy: Box<dyn CatalogInvocationAttachment>) -> Self {
        Self(Some(policy))
    }

    pub(crate) fn enter(
        &self,
        frame: &CatalogInvocationFrame,
        registrar: &mut CatalogInvocationRegistrar,
    ) -> Result<()> {
        self.0
            .as_ref()
            .expect("live attachment")
            .enter(frame, registrar)
    }

    pub(crate) fn retire(&mut self, outcome: &mut Option<DriverError>) {
        let policy = self.0.take();
        record_failure(
            outcome,
            catch_provider_panic(|| drop(policy), "attachment policy destructor panicked"),
        );
    }
}

impl Drop for OwnedAttachment {
    fn drop(&mut self) {
        self.retire(&mut None);
    }
}

fn record_failure(outcome: &mut Option<DriverError>, result: Result<()>) {
    if let Err(failure) = result {
        if let Some(primary) = outcome {
            primary.message.push_str(&format!("; {failure}"));
        } else {
            *outcome = Some(failure);
        }
    }
}
