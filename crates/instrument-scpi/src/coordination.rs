//! Explicitly bound shared message-bus ownership. No address/alias guessing or
//! device command policy; native interface clear is supplied by the host.
use crate::*;
use std::{
    collections::{BTreeMap, VecDeque},
    future::Future,
    pin::Pin,
    sync::{Arc, Condvar, Mutex},
    task::{Context, Poll, Waker},
    time::{Duration, Instant},
};
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
pub struct BusKey {
    pub provider: String,
    pub board: u32,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub struct DeviceAddress {
    pub primary: u8,
    pub secondary: Option<u8>,
}
#[derive(Debug, Clone)]
pub struct BusBinding {
    pub endpoint: Endpoint,
    pub bus: BusKey,
    pub device: DeviceAddress,
}
#[derive(Debug, Clone, Copy)]
pub struct BusSnapshot {
    pub active: bool,
    pub pending: usize,
    pub generation: u64,
    pub fenced: bool,
    pub failed: bool,
}
/// A custom unbound callback is trusted to address exactly the registered bus.
/// Standard providers return their checked provider/board identity.
pub trait InterfaceClear: Send + Sync {
    fn bound_bus(&self) -> Option<&BusKey> {
        None
    }
    fn clear_interface(&self, remaining: Duration) -> Result<()>;
}
#[derive(Default)]
struct State {
    active: bool,
    active_owner: Option<u64>,
    sessions: std::collections::BTreeSet<DeviceAddress>,
    generation: u64,
    fenced: bool,
    failed: bool,
    next_ticket: u64,
    queue: VecDeque<u64>,
    wakers: BTreeMap<u64, Waker>,
    devices: BTreeMap<DeviceAddress, bool>,
    callback_thread: Option<std::thread::ThreadId>,
    active_waker: Option<(u64, Waker)>,
}
struct Board {
    state: Mutex<State>,
    changed: Condvar,
    clear: Option<Arc<dyn InterfaceClear>>,
}
impl Board {
    fn notify(&self) {
        let wakers = self
            .state
            .lock()
            .unwrap()
            .wakers
            .values()
            .cloned()
            .collect::<Vec<_>>();
        let active = self
            .state
            .lock()
            .unwrap()
            .active_waker
            .as_ref()
            .map(|(_, w)| w.clone());
        self.changed.notify_all();
        if let Some(w) = active {
            w.wake();
        }
        for w in wakers {
            w.wake();
        }
    }
}
#[derive(Clone, Default)]
pub struct BusCoordinator {
    boards: Arc<Mutex<BTreeMap<BusKey, Arc<Board>>>>,
}
fn key_valid(key: &BusKey) -> bool {
    !key.provider.is_empty()
        && key.provider.len() <= 128
        && key
            .provider
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-' | b'.'))
}
fn cancelled() -> DriverError {
    error(ErrorKind::Cancelled, "message bus generation cancelled")
}
fn poisoned() -> DriverError {
    error(
        ErrorKind::SessionNeedsRecovery,
        "physical device or bus requires explicit recovery",
    )
}
impl BusCoordinator {
    pub fn register_bus(&self, key: BusKey, clear: Option<Arc<dyn InterfaceClear>>) -> Result<()> {
        if !key_valid(&key) {
            return Err(error(
                ErrorKind::InvalidArgument,
                "invalid provider namespace",
            ));
        }
        if clear
            .as_ref()
            .and_then(|c| c.bound_bus())
            .is_some_and(|bound| bound != &key)
        {
            return Err(error(
                ErrorKind::InvalidArgument,
                "interface-clear identity differs from registered bus",
            ));
        }
        let mut all = self.boards.lock().unwrap();
        if all.contains_key(&key) {
            return Err(error(ErrorKind::InvalidArgument, "bus already registered"));
        }
        all.insert(
            key,
            Arc::new(Board {
                state: Mutex::new(State::default()),
                changed: Condvar::new(),
                clear,
            }),
        );
        Ok(())
    }
    fn board(&self, key: &BusKey) -> Result<Arc<Board>> {
        self.boards
            .lock()
            .unwrap()
            .get(key)
            .cloned()
            .ok_or_else(|| error(ErrorKind::InvalidArgument, "bus not registered"))
    }
    pub fn cancel_bus(&self, key: &BusKey) -> Result<()> {
        let board = self.board(key)?;
        let wakers = {
            let mut s = board.state.lock().unwrap();
            s.queue.clear();
            s.generation = s.generation.checked_add(1).ok_or_else(|| {
                error(ErrorKind::SessionNeedsRecovery, "bus generation exhausted")
            })?;
            std::mem::take(&mut s.wakers)
                .into_values()
                .collect::<Vec<_>>()
        };
        board.notify();
        for w in wakers {
            w.wake();
        }
        Ok(())
    }
    /// Reserves admission before cancelling. The callback runs only after native
    /// work drains; callbacks must never reenter. Native IFC may ignore the I/O
    /// timeout: admission remains fenced until return, then the deadline is checked.
    /// IFC does not clear per-device quarantine or recover device output queues.
    pub fn abort_bus(&self, key: &BusKey, timeout: Duration) -> Result<()> {
        if timeout.is_zero() || timeout > Duration::from_secs(600) {
            return Err(error(ErrorKind::InvalidArgument, "invalid abort deadline"));
        }
        let board = self.board(key)?;
        let clear = board.clear.clone().ok_or_else(unsupported_io)?;
        let start = Instant::now();
        let mut s = board.state.lock().unwrap();
        if CURRENT.with(|c| {
            c.borrow()
                .iter()
                .any(|(b, id)| *b == board_id(&board) && Some(*id) == s.active_owner)
        }) {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "cannot abort the board held by this operation",
            ));
        }
        if s.fenced {
            return Err(error(
                ErrorKind::SessionClosing,
                "another bus abort owns admission",
            ));
        }
        s.generation = s.generation.checked_add(1).ok_or_else(poisoned)?;
        s.queue.clear();
        let wakers = std::mem::take(&mut s.wakers)
            .into_values()
            .collect::<Vec<_>>();
        s.fenced = true;
        drop(s);
        board.notify();
        for w in wakers {
            w.wake();
        }
        let mut s = board.state.lock().unwrap();
        while s.active {
            let Some(remaining) = timeout
                .checked_sub(start.elapsed())
                .filter(|d| !d.is_zero())
            else {
                s.fenced = false;
                s.failed = true;
                drop(s);
                board.notify();
                return Err(error(
                    ErrorKind::Timeout,
                    "active native I/O did not drain before bus abort deadline",
                ));
            };
            s = board
                .changed
                .wait_timeout(s, remaining.min(Duration::from_millis(2)))
                .unwrap()
                .0;
        }
        let Some(remaining) = timeout
            .checked_sub(start.elapsed())
            .filter(|d| !d.is_zero())
        else {
            s.fenced = false;
            s.failed = true;
            drop(s);
            board.notify();
            return Err(error(ErrorKind::Timeout, "bus abort deadline exceeded"));
        };
        s.callback_thread = Some(std::thread::current().id());
        drop(s);
        let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            clear.clear_interface(remaining)
        }))
        .unwrap_or_else(|_| Err(error(ErrorKind::Transport, "interface-clear host panicked")));
        let mut s = board.state.lock().unwrap();
        s.callback_thread = None;
        s.fenced = false;
        let expired = start.elapsed() > timeout;
        s.failed = result.is_err() || expired;
        drop(s);
        board.notify();
        result?;
        if expired {
            return Err(error(
                ErrorKind::Timeout,
                "interface-clear host exceeded deadline",
            ));
        }
        Ok(())
    }
    pub fn snapshot(&self, key: &BusKey) -> Result<BusSnapshot> {
        let b = self.board(key)?;
        let s = b.state.lock().unwrap();
        Ok(BusSnapshot {
            active: s.active,
            pending: s.queue.len(),
            generation: s.generation,
            fenced: s.fenced,
            failed: s.failed,
        })
    }
    pub fn needs_recovery(&self, key: &BusKey, device: DeviceAddress) -> Result<bool> {
        let board = self.board(key)?;
        let s = board.state.lock().unwrap();
        Ok(s.failed || s.devices.get(&device).copied().unwrap_or(false))
    }
}
thread_local! { static CURRENT:std::cell::RefCell<Vec<(usize,u64)>>=const{std::cell::RefCell::new(Vec::new())}; }
fn board_id(board: &Arc<Board>) -> usize {
    Arc::as_ptr(board) as usize
}
struct LeaseContext {
    board: Arc<Board>,
    id: u64,
}
struct ContextScope {
    board: Arc<Board>,
    id: u64,
    _not_send: std::marker::PhantomData<std::rc::Rc<()>>,
}
impl InvocationScope for ContextScope {}
impl Drop for ContextScope {
    fn drop(&mut self) {
        CURRENT.with(|stack| {
            let mut stack = stack.borrow_mut();
            if let Some(index) = stack
                .iter()
                .rposition(|v| *v == (board_id(&self.board), self.id))
            {
                stack.remove(index);
            }
        });
    }
}
impl TransactionContext for LeaseContext {
    fn enter(&self) -> Box<dyn InvocationScope> {
        CURRENT.with(|s| s.borrow_mut().push((board_id(&self.board), self.id)));
        Box::new(ContextScope {
            board: self.board.clone(),
            id: self.id,
            _not_send: std::marker::PhantomData,
        })
    }
}
#[derive(Default)]
struct TransactionState {
    in_flight: usize,
    started: bool,
    recovered: bool,
    completed: bool,
    failed: bool,
    release_requested: bool,
    released: bool,
    slot: Option<std::sync::Weak<Mutex<Option<Arc<Transaction>>>>>,
}
struct Transaction {
    board: Arc<Board>,
    device: DeviceAddress,
    generation: u64,
    recovery: bool,
    id: u64,
    state: Mutex<TransactionState>,
}
impl Transaction {
    fn check_board(&self, s: &State) -> Result<()> {
        self.check_board_progress(s, true)
    }
    fn check_board_progress(&self, s: &State, dispatched: bool) -> Result<()> {
        if s.generation != self.generation {
            return Err(if dispatched {
                cancelled()
            } else {
                error(
                    ErrorKind::CancelledBeforeDispatch,
                    "bus generation cancelled before physical dispatch",
                )
            });
        }
        if s.failed || s.active_owner != Some(self.id) {
            return Err(poisoned());
        }
        Ok(())
    }
    fn start(self: &Arc<Self>, recovery_io: bool) -> Result<CallGuard> {
        if !CURRENT.with(|s| s.borrow().last() == Some(&(board_id(&self.board), self.id))) {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "message I/O outside its operation context",
            ));
        }
        let mut t = self.state.lock().unwrap();
        if t.release_requested || t.released || t.completed || t.in_flight != 0 {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "message lease is terminal or already transferring",
            ));
        }
        if t.failed {
            return Err(poisoned());
        }
        if self.recovery && !t.recovered && !recovery_io {
            return Err(error(
                ErrorKind::SessionNeedsRecovery,
                "only clean-boundary recovery is allowed before recovery confirmation",
            ));
        }
        self.check_board(&self.board.state.lock().unwrap())?;
        instrument_api::cancellation::dispatching();
        t.started = true;
        t.in_flight = 1;
        drop(t);
        Ok(CallGuard {
            transaction: self.clone(),
            finished: false,
        })
    }
    fn finalize(
        self: &Arc<Self>,
        slot: Option<std::sync::Weak<Mutex<Option<Arc<Transaction>>>>>,
        poison: bool,
    ) {
        if let Some(slot) = slot.and_then(|v| v.upgrade()) {
            let mut current = slot.lock().unwrap();
            if current.as_ref().is_some_and(|v| Arc::ptr_eq(v, self)) {
                *current = None;
            }
        }
        let mut s = self.board.state.lock().unwrap();
        if poison {
            s.devices.insert(self.device, true);
        }
        if s.active_owner == Some(self.id) {
            s.active = false;
            s.active_owner = None;
        }
        drop(s);
        self.board.notify();
    }
    fn wait_check(&self) -> Result<()> {
        let t = self.state.lock().unwrap();
        if t.release_requested || t.released || t.completed || t.failed {
            return Err(error(ErrorKind::SessionClosing, "lease no longer active"));
        }
        let board = self.board.state.lock().unwrap();
        self.check_board_progress(&board, t.started)
    }
    fn request_release(self: &Arc<Self>) {
        let mut t = self.state.lock().unwrap();
        t.release_requested = true;
        if t.in_flight != 0 || t.released {
            return;
        }
        t.released = true;
        let poison = t.started && (!t.completed || t.failed);
        let slot = t.slot.take();
        drop(t);
        self.finalize(slot, poison);
    }
}
struct CallGuard {
    transaction: Arc<Transaction>,
    finished: bool,
}
impl CallGuard {
    fn finish<T>(mut self, result: Result<T>, recovery: bool) -> Result<T> {
        let mut t = self.transaction.state.lock().unwrap();
        let result = match result {
            Err(e) => Err(e),
            Ok(value) => {
                if t.release_requested || t.completed || t.released {
                    Err(error(
                        ErrorKind::SessionClosing,
                        "message lease released while host transfer was active",
                    ))
                } else {
                    self.transaction
                        .check_board(&self.transaction.board.state.lock().unwrap())
                        .map(|_| value)
                }
            }
        };
        if result.is_err() {
            t.failed = true;
        } else if recovery {
            t.recovered = true;
        }
        self.finished = true;
        drop(t);
        result
    }
}
impl Drop for CallGuard {
    fn drop(&mut self) {
        let mut t = self.transaction.state.lock().unwrap();
        if !self.finished {
            t.failed = true;
        }
        t.in_flight -= 1;
        if !t.release_requested || t.in_flight != 0 || t.released {
            return;
        }
        t.released = true;
        let poison = t.started && (!t.completed || t.failed);
        let slot = t.slot.take();
        drop(t);
        self.transaction.finalize(slot, poison);
    }
}
type Slot = Arc<Mutex<Option<Arc<Transaction>>>>;
struct Lease {
    transaction: Arc<Transaction>,
}
impl TransactionLease for Lease {
    fn fail(&mut self) {
        let mut t = self.transaction.state.lock().unwrap();
        t.failed = true;
        t.completed = false;
    }
    fn settle(&mut self, duration: Duration) -> Result<()> {
        let start = Instant::now();
        loop {
            {
                let state = self.transaction.state.lock().unwrap();
                instrument_api::cancellation::check(state.started)?;
            }
            self.transaction.wait_check()?;
            let mut s = self.transaction.board.state.lock().unwrap();
            if s.generation != self.transaction.generation {
                drop(s);
                // Generation is monotonic. Re-read progress in normal lock
                // order rather than classifying with an earlier Started value.
                return self.transaction.wait_check();
            }
            self.transaction.check_board(&s)?;
            let Some(remaining) = duration
                .checked_sub(start.elapsed())
                .filter(|d| !d.is_zero())
            else {
                return Ok(());
            };
            s = self
                .transaction
                .board
                .changed
                .wait_timeout(s, remaining.min(Duration::from_millis(2)))
                .unwrap()
                .0;
            if s.generation != self.transaction.generation {
                drop(s);
                // Generation is monotonic. Re-read progress in normal lock
                // order rather than classifying with an earlier Started value.
                return self.transaction.wait_check();
            }
            self.transaction.check_board(&s)?;
            drop(s);
        }
    }
    #[cfg(feature = "async")]
    fn settle_async(&mut self, duration: Duration) -> DriverFuture<'_, ()> {
        Box::pin(Settling {
            transaction: self.transaction.clone(),
            timer: futures_timer::Delay::new(duration),
        })
    }

    fn context(&self) -> Option<Arc<dyn TransactionContext>> {
        Some(Arc::new(LeaseContext {
            board: self.transaction.board.clone(),
            id: self.transaction.id,
        }))
    }
    fn complete(&mut self) -> Result<()> {
        let transaction = &self.transaction;
        let mut t = transaction.state.lock().unwrap();
        if t.completed || t.release_requested || t.released || t.in_flight != 0 || t.failed {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "cannot complete terminal,failed or transferring lease",
            ));
        }
        let mut s = transaction.board.state.lock().unwrap();
        transaction.check_board(&s)?;
        if transaction.recovery {
            if !t.recovered {
                return Err(error(
                    ErrorKind::DriverContractViolation,
                    "no clean-boundary recovery proof",
                ));
            }
            s.devices.insert(transaction.device, false);
        }
        t.completed = true;
        Ok(())
    }
}
impl Drop for Lease {
    fn drop(&mut self) {
        self.transaction.request_release();
    }
}
#[cfg(feature = "async")]
struct Settling {
    transaction: Arc<Transaction>,
    timer: futures_timer::Delay,
}
#[cfg(feature = "async")]
impl Future for Settling {
    type Output = Result<()>;
    fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
        let this = self.get_mut();
        if let Err(e) = this.transaction.wait_check() {
            return Poll::Ready(Err(e));
        }
        if Pin::new(&mut this.timer).poll(cx).is_ready() {
            return Poll::Ready(Ok(()));
        }
        let progress = this.transaction.state.lock().unwrap();
        let mut s = this.transaction.board.state.lock().unwrap();
        if let Err(e) = this.transaction.check_board_progress(&s, progress.started) {
            return Poll::Ready(Err(e));
        }
        s.active_waker = Some((this.transaction.id, cx.waker().clone()));
        Poll::Pending
    }
}
#[cfg(feature = "async")]
impl Drop for Settling {
    fn drop(&mut self) {
        let mut s = self.transaction.board.state.lock().unwrap();
        if s.active_waker
            .as_ref()
            .is_some_and(|(id, _)| *id == self.transaction.id)
        {
            s.active_waker = None;
        }
    }
}
struct Reservation {
    board: Arc<Board>,
    device: DeviceAddress,
    released: std::sync::atomic::AtomicBool,
}
impl Reservation {
    fn new(board: Arc<Board>, device: DeviceAddress) -> Result<Self> {
        let mut s = board.state.lock().unwrap();
        if !s.sessions.insert(device) {
            return Err(error(
                ErrorKind::InvalidArgument,
                "physical device already has an opened coordinated session",
            ));
        }
        drop(s);
        Ok(Self {
            board,
            device,
            released: std::sync::atomic::AtomicBool::new(false),
        })
    }
}
impl Reservation {
    fn release(&self) {
        if !self
            .released
            .swap(true, std::sync::atomic::Ordering::AcqRel)
        {
            self.board
                .state
                .lock()
                .unwrap()
                .sessions
                .remove(&self.device);
        }
    }
}
impl Drop for Reservation {
    fn drop(&mut self) {
        self.release();
    }
}
struct Acquire {
    board: Arc<Board>,
    device: DeviceAddress,
    recovery: bool,
    generation: Option<u64>,
    ticket: Option<u64>,
}
impl Acquire {
    fn new(board: Arc<Board>, device: DeviceAddress, recovery: bool) -> Self {
        Self {
            board,
            device,
            recovery,
            generation: None,
            ticket: None,
        }
    }
    fn attempt(&mut self, s: &mut State) -> Result<Option<Lease>> {
        if s.callback_thread == Some(std::thread::current().id())
            || s.active_owner.is_some_and(|id| {
                CURRENT.with(|stack| stack.borrow().contains(&(board_id(&self.board), id)))
            })
        {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "interface-clear callback reentered bus",
            ));
        }
        let generation = *self.generation.get_or_insert(s.generation);
        if generation != s.generation {
            return Err(error(
                ErrorKind::CancelledBeforeDispatch,
                "bus request cancelled before native dispatch",
            ));
        }
        if s.failed || !self.recovery && s.devices.get(&self.device).copied().unwrap_or(false) {
            return Err(poisoned());
        }
        let ticket = match self.ticket {
            Some(v) => v,
            None => {
                let v = s.next_ticket;
                s.next_ticket = s.next_ticket.checked_add(1).ok_or_else(poisoned)?;
                s.queue.push_back(v);
                self.ticket = Some(v);
                v
            }
        };
        if !s.active && !s.fenced && s.queue.front() == Some(&ticket) {
            s.queue.pop_front();
            s.wakers.remove(&ticket);
            self.ticket = None;
            s.active = true;
            s.active_owner = Some(ticket);
            return Ok(Some(Lease {
                transaction: Arc::new(Transaction {
                    board: self.board.clone(),
                    device: self.device,
                    generation,
                    recovery: self.recovery,
                    id: ticket,
                    state: Mutex::new(TransactionState::default()),
                }),
            }));
        }
        Ok(None)
    }
    fn blocking(mut self) -> Result<Lease> {
        let board = self.board.clone();
        let mut s = board.state.lock().unwrap();
        loop {
            if let Some(lease) = self.attempt(&mut s)? {
                return Ok(lease);
            }
            instrument_api::cancellation::check(false)?;
            s = board
                .changed
                .wait_timeout(s, Duration::from_millis(2))
                .unwrap()
                .0;
        }
    }
}
impl Future for Acquire {
    type Output = Result<Lease>;
    fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
        let this = self.get_mut();
        let board = this.board.clone();
        let mut s = board.state.lock().unwrap();
        match this.attempt(&mut s) {
            Ok(Some(lease)) => {
                instrument_api::cancellation::verified_admission_untouched();
                Poll::Ready(Ok(lease))
            }
            Err(e) => Poll::Ready(Err(e)),
            Ok(None) => {
                instrument_api::cancellation::verified_admission_pending();
                s.wakers.insert(this.ticket.unwrap(), cx.waker().clone());
                Poll::Pending
            }
        }
    }
}
impl Drop for Acquire {
    fn drop(&mut self) {
        if let Some(ticket) = self.ticket.take() {
            let mut s = self.board.state.lock().unwrap();
            s.queue.retain(|v| *v != ticket);
            s.wakers.remove(&ticket);
            drop(s);
            self.board.notify();
        }
    }
}
fn routes(
    bindings: Vec<BusBinding>,
    coordinator: &BusCoordinator,
) -> Result<BTreeMap<(String, String), BusBinding>> {
    if bindings.is_empty() || bindings.len() > 4096 {
        return Err(error(
            ErrorKind::InvalidArgument,
            "1..4096 resolved bus bindings required",
        ));
    }
    let mut routes = BTreeMap::new();
    for binding in bindings {
        coordinator.board(&binding.bus)?;
        if binding.device.primary > 30
            || binding.device.secondary.is_some_and(|v| v > 30)
            || binding.endpoint.scheme.trim().is_empty()
            || !binding.endpoint.scheme.is_ascii()
            || binding.endpoint.address.is_empty()
        {
            return Err(error(
                ErrorKind::InvalidArgument,
                "invalid canonical device/bus binding",
            ));
        }
        let key = endpoint_key(&binding.endpoint);
        if routes.insert(key, binding).is_some() {
            return Err(error(
                ErrorKind::InvalidArgument,
                "duplicate endpoint binding",
            ));
        }
    }
    Ok(routes)
}
#[derive(Clone)]
pub struct CoordinatedConnector {
    source: Arc<dyn Connector>,
    coordinator: BusCoordinator,
    routes: BTreeMap<(String, String), BusBinding>,
}
impl CoordinatedConnector {
    pub fn new(
        source: Arc<dyn Connector>,
        coordinator: BusCoordinator,
        bindings: Vec<BusBinding>,
    ) -> Result<Self> {
        Ok(Self {
            source,
            routes: routes(bindings, &coordinator)?,
            coordinator,
        })
    }
}
struct CoordinatedIo {
    inner: Box<dyn MessageIo>,
    board: Arc<Board>,
    device: DeviceAddress,
    slot: Slot,
    closed: bool,
    _reservation: Reservation,
}
fn active(slot: &Slot) -> Result<Arc<Transaction>> {
    slot.lock().unwrap().clone().ok_or_else(|| {
        error(
            ErrorKind::DriverContractViolation,
            "message IO requires a whole-operation lease",
        )
    })
}
fn attach(lease: Lease, slot: &Slot) -> Result<Option<Box<dyn TransactionLease>>> {
    let mut current = slot.lock().unwrap();
    if current.is_some() {
        return Err(error(
            ErrorKind::DriverContractViolation,
            "nested message transaction",
        ));
    }
    lease.transaction.state.lock().unwrap().slot = Some(Arc::downgrade(slot));
    *current = Some(lease.transaction.clone());
    drop(current);
    Ok(Some(Box::new(lease)))
}
impl Connector for CoordinatedConnector {
    fn open(&self, context: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        let binding = self
            .routes
            .get(&endpoint_key(&context.candidate.endpoint))
            .ok_or_else(|| error(ErrorKind::InvalidArgument, "unresolved bus endpoint"))?;
        let board = self.coordinator.board(&binding.bus)?;
        let reservation = Reservation::new(board.clone(), binding.device)?;
        Ok(Box::new(CoordinatedIo {
            inner: self.source.open(context)?,
            board,
            device: binding.device,
            slot: Arc::new(Mutex::new(None)),
            closed: false,
            _reservation: reservation,
        }))
    }
}
impl MessageIo for CoordinatedIo {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            exclusive_session: true,
            ..self.inner.capabilities()
        }
    }
    fn begin_transaction(&mut self, recovery: bool) -> Result<Option<Box<dyn TransactionLease>>> {
        if self.closed {
            return Err(error(ErrorKind::SessionClosed, "message session closed"));
        }
        if self.slot.lock().unwrap().is_some() {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "nested message transaction",
            ));
        }
        attach(
            Acquire::new(self.board.clone(), self.device, recovery).blocking()?,
            &self.slot,
        )
    }
    fn write(&mut self, message: &str) -> Result<()> {
        let guard = active(&self.slot)?.start(false)?;
        guard.finish(self.inner.write(message), false)
    }
    fn query(&mut self, message: &str) -> Result<String> {
        let guard = active(&self.slot)?.start(false)?;
        guard.finish(self.inner.query(message), false)
    }
    fn query_bounded(&mut self, message: &str, max: usize) -> Result<String> {
        let guard = active(&self.slot)?.start(false)?;
        guard.finish(self.inner.query_bounded(message, max), false)
    }
    fn query_bytes(&mut self, message: &str, max: usize) -> Result<Vec<u8>> {
        let guard = active(&self.slot)?.start(false)?;
        guard.finish(self.inner.query_bytes(message, max), false)
    }
    fn read_status_byte(&mut self, remaining: Duration) -> Result<u8> {
        let guard = active(&self.slot)?.start(false)?;
        guard.finish(self.inner.read_status_byte(remaining), false)
    }
    fn device_clear(&mut self) -> Result<()> {
        let guard = active(&self.slot)?.start(true)?;
        guard.finish(self.inner.device_clear(), true)
    }
    fn recover(&mut self) -> Result<()> {
        let guard = active(&self.slot)?.start(true)?;
        guard.finish(self.inner.recover(), true)
    }
    fn close(&mut self) -> Result<()> {
        if self.closed {
            return Ok(());
        }
        if self.slot.lock().unwrap().is_some() {
            return Err(error(
                ErrorKind::SessionClosing,
                "cannot close active message transaction",
            ));
        }
        let result = self.inner.close();
        self.closed = true;
        if result.is_err() {
            self.board
                .state
                .lock()
                .unwrap()
                .devices
                .insert(self.device, true);
        }
        self._reservation.release();
        result
    }
}
#[cfg(feature = "async")]
#[derive(Clone)]
pub struct CoordinatedAsyncConnector {
    source: Arc<dyn AsyncConnector>,
    coordinator: BusCoordinator,
    routes: BTreeMap<(String, String), BusBinding>,
}
#[cfg(feature = "async")]
impl CoordinatedAsyncConnector {
    pub fn new(
        source: Arc<dyn AsyncConnector>,
        coordinator: BusCoordinator,
        bindings: Vec<BusBinding>,
    ) -> Result<Self> {
        Ok(Self {
            source,
            routes: routes(bindings, &coordinator)?,
            coordinator,
        })
    }
}
#[cfg(feature = "async")]
struct CoordinatedAsyncIo {
    inner: Box<dyn AsyncMessageIo>,
    board: Arc<Board>,
    device: DeviceAddress,
    slot: Slot,
    closed: bool,
    _reservation: Reservation,
}
#[cfg(feature = "async")]
impl AsyncConnector for CoordinatedAsyncConnector {
    fn open<'a>(
        &'a self,
        context: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
        Box::pin(async move {
            let binding = self
                .routes
                .get(&endpoint_key(&context.candidate.endpoint))
                .ok_or_else(|| error(ErrorKind::InvalidArgument, "unresolved bus endpoint"))?;
            let board = self.coordinator.board(&binding.bus)?;
            let reservation = Reservation::new(board.clone(), binding.device)?;
            Ok(Box::new(CoordinatedAsyncIo {
                inner: self.source.open(context).await?,
                board,
                device: binding.device,
                slot: Arc::new(Mutex::new(None)),
                closed: false,
                _reservation: reservation,
            }) as Box<dyn AsyncMessageIo>)
        })
    }
}
#[cfg(feature = "async")]
impl AsyncMessageIo for CoordinatedAsyncIo {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            exclusive_session: true,
            ..self.inner.capabilities()
        }
    }
    fn begin_transaction(
        &mut self,
        recovery: bool,
    ) -> DriverFuture<'_, Option<Box<dyn TransactionLease>>> {
        Box::pin(async move {
            if self.closed {
                return Err(error(ErrorKind::SessionClosed, "message session closed"));
            }
            if self.slot.lock().unwrap().is_some() {
                return Err(error(
                    ErrorKind::DriverContractViolation,
                    "nested message transaction",
                ));
            }
            attach(
                Acquire::new(self.board.clone(), self.device, recovery).await?,
                &self.slot,
            )
        })
    }
    fn write<'a>(&'a mut self, message: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(false)?;
            guard.finish(self.inner.write(message).await, false)
        })
    }
    fn query<'a>(&'a mut self, message: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(false)?;
            guard.finish(self.inner.query(message).await, false)
        })
    }
    fn query_bounded<'a>(&'a mut self, message: &'a str, max: usize) -> DriverFuture<'a, String> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(false)?;
            guard.finish(self.inner.query_bounded(message, max).await, false)
        })
    }
    fn query_bytes<'a>(&'a mut self, message: &'a str, max: usize) -> DriverFuture<'a, Vec<u8>> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(false)?;
            guard.finish(self.inner.query_bytes(message, max).await, false)
        })
    }
    fn read_status_byte(&mut self, remaining: Duration) -> DriverFuture<'_, u8> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(false)?;
            guard.finish(self.inner.read_status_byte(remaining).await, false)
        })
    }
    fn device_clear(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(true)?;
            guard.finish(self.inner.device_clear().await, true)
        })
    }
    fn recover(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            let guard = active(&self.slot)?.start(true)?;
            guard.finish(self.inner.recover().await, true)
        })
    }
    fn close(&mut self) -> Result<()> {
        if self.closed {
            return Ok(());
        }
        if self.slot.lock().unwrap().is_some() {
            return Err(error(
                ErrorKind::SessionClosing,
                "cannot close active message transaction",
            ));
        }
        let result = self.inner.close();
        self.closed = true;
        if result.is_err() {
            self.board
                .state
                .lock()
                .unwrap()
                .devices
                .insert(self.device, true);
        }
        self._reservation.release();
        result
    }
}
