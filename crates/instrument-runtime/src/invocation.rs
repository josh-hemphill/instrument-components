//! Internal logical SDK ancestry and active wait dependencies. Metadata contains
//! no handle/backend references and no provider callback runs under this gate.
use super::*;
use std::{
    collections::HashMap,
    sync::{atomic::AtomicU64, OnceLock},
    thread::ThreadId,
};
#[cfg(feature = "async")]
use std::{
    future::Future,
    pin::Pin,
    task::{Context, Poll},
};
static NEXT: AtomicU64 = AtomicU64::new(1);
fn identity() -> u64 {
    let mut current = NEXT.load(Ordering::Relaxed);
    loop {
        let next = current
            .checked_add(1)
            .expect("SDK context identity exhausted");
        match NEXT.compare_exchange_weak(current, next, Ordering::Relaxed, Ordering::Relaxed) {
            Ok(_) => return current,
            Err(observed) => current = observed,
        }
    }
}
#[derive(Clone)]
pub(crate) struct Owner(Arc<Identity>);
struct Identity {
    id: u64,
}
impl Default for Owner {
    fn default() -> Self {
        Self(Arc::new(Identity { id: identity() }))
    }
}
struct Frame {
    owner: Owner,
    active: AtomicBool,
}
#[derive(Clone, Default)]
pub(crate) struct Snapshot(Vec<Arc<Frame>>);
struct Link {
    id: u64,
    callers: Snapshot,
}
#[derive(Default)]
struct Graph {
    current: HashMap<ThreadId, Snapshot>,
    waits: HashMap<u64, Vec<Arc<Link>>>,
}
fn graph() -> &'static Mutex<Graph> {
    static GRAPH: OnceLock<Mutex<Graph>> = OnceLock::new();
    GRAPH.get_or_init(|| Mutex::new(Graph::default()))
}
pub(crate) fn capture() -> Snapshot {
    graph()
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .current
        .get(&std::thread::current().id())
        .cloned()
        .unwrap_or_default()
}
fn reaches(graph: &Graph, first: &Snapshot, target: &Owner) -> bool {
    let mut pending = first.0.clone();
    let mut seen = BTreeSet::new();
    while let Some(frame) = pending.pop() {
        if !frame.active.load(Ordering::Acquire) || !seen.insert(frame.owner.0.id) {
            continue;
        }
        if frame.owner.0.id == target.0.id {
            return true;
        }
        if let Some(links) = graph.waits.get(&frame.owner.0.id) {
            for link in links {
                pending.extend(link.callers.0.iter().cloned());
            }
        }
    }
    false
}
fn refused() -> DriverError {
    error(
        ErrorKind::DriverContractViolation,
        "provider must not join or invoke work depending on its own handle",
    )
}
pub(crate) fn reject(owner: &Owner) -> Result<()> {
    let graph = graph().lock().unwrap_or_else(|p| p.into_inner());
    if graph
        .current
        .get(&std::thread::current().id())
        .is_some_and(|current| reaches(&graph, current, owner))
    {
        Err(refused())
    } else {
        Ok(())
    }
}
pub(crate) struct Wait {
    owner: Owner,
    id: Option<u64>,
}
pub(crate) fn begin_wait(owner: &Owner) -> Result<Wait> {
    let mut graph = graph().lock().unwrap_or_else(|p| p.into_inner());
    let current = graph
        .current
        .get(&std::thread::current().id())
        .cloned()
        .unwrap_or_default();
    if reaches(&graph, &current, owner) {
        return Err(refused());
    }
    let id = if current
        .0
        .iter()
        .any(|frame| frame.active.load(Ordering::Acquire))
    {
        let id = identity();
        graph
            .waits
            .entry(owner.0.id)
            .or_default()
            .push(Arc::new(Link {
                id,
                callers: current,
            }));
        Some(id)
    } else {
        None
    };
    Ok(Wait {
        owner: owner.clone(),
        id,
    })
}
impl Drop for Wait {
    fn drop(&mut self) {
        if let Some(id) = self.id {
            let mut graph = graph().lock().unwrap_or_else(|p| p.into_inner());
            if let Some(links) = graph.waits.get_mut(&self.owner.0.id) {
                links.retain(|link| link.id != id);
                if links.is_empty() {
                    graph.waits.remove(&self.owner.0.id);
                }
            }
        }
    }
}
struct Restore {
    previous: Option<Snapshot>,
    thread: ThreadId,
    _local: std::marker::PhantomData<std::rc::Rc<()>>,
}
fn restore(snapshot: Snapshot) -> Restore {
    let thread = std::thread::current().id();
    let previous = graph()
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .current
        .insert(thread, snapshot);
    Restore {
        previous,
        thread,
        _local: std::marker::PhantomData,
    }
}
impl Drop for Restore {
    fn drop(&mut self) {
        let mut graph = graph().lock().unwrap_or_else(|p| p.into_inner());
        match self.previous.take() {
            Some(previous) => {
                graph.current.insert(self.thread, previous);
            }
            None => {
                graph.current.remove(&self.thread);
            }
        }
    }
}
pub(crate) struct Execution {
    frame: Arc<Frame>,
    _restore: Restore,
    #[cfg(feature = "async")]
    _attachment_shadow: crate::attachment::AmbientScope,
}
pub(crate) fn enter(owner: &Owner) -> Execution {
    enter_with(owner, capture())
}
pub(crate) fn enter_with(owner: &Owner, mut parents: Snapshot) -> Execution {
    let frame = Arc::new(Frame {
        owner: owner.clone(),
        active: AtomicBool::new(true),
    });
    parents.0.push(frame.clone());
    let restore = restore(parents);
    Execution {
        frame,
        _restore: restore,
        #[cfg(feature = "async")]
        _attachment_shadow: crate::attachment::AmbientScope::shadow(),
    }
}
impl Drop for Execution {
    fn drop(&mut self) {
        self.frame.active.store(false, Ordering::Release);
    }
}
#[cfg(feature = "async")]
pub(crate) struct ScopedFuture<F> {
    future: Option<Pin<Box<F>>>,
    frame: Arc<Frame>,
    parents: Snapshot,
}
#[cfg(feature = "async")]
pub(crate) fn scope<F: Future>(owner: &Owner, future: F) -> ScopedFuture<F> {
    scope_with(owner, capture(), future)
}
#[cfg(feature = "async")]
pub(crate) fn scope_with<F: Future>(
    owner: &Owner,
    mut parents: Snapshot,
    future: F,
) -> ScopedFuture<F> {
    let frame = Arc::new(Frame {
        owner: owner.clone(),
        active: AtomicBool::new(true),
    });
    parents.0.push(frame.clone());
    ScopedFuture {
        future: Some(Box::pin(future)),
        frame,
        parents,
    }
}
#[cfg(feature = "async")]
impl<F: Future> Future for ScopedFuture<F> {
    type Output = F::Output;
    fn poll(self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<Self::Output> {
        let _attachment_shadow = crate::attachment::AmbientScope::shadow();
        let this = self.get_mut();
        let _restore = restore(this.parents.clone());
        this.future.as_mut().unwrap().as_mut().poll(context)
    }
}
#[cfg(feature = "async")]
impl<F> Drop for ScopedFuture<F> {
    fn drop(&mut self) {
        let _attachment_shadow = crate::attachment::AmbientScope::shadow();
        let _restore = restore(self.parents.clone());
        let _ = catch_provider_panic(
            || drop(self.future.take()),
            "native context future destruction panicked",
        );
        self.frame.active.store(false, Ordering::Release);
    }
}
