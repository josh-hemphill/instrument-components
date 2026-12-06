use crate::clients::CallPolicy;
use crate::{
    budget::Budget,
    clients::{requirements, Outcome},
    state::err,
    *,
};
use instrument_api::{
    cancellation::{self, CancellationFlag},
    catalog::*,
};
use std::{sync::Arc, time::Duration};
/// Logical reservation only. Drop never resets, powers off, ends polling, or
/// claims an acquired backend epoch was retired.
pub struct DeviceReservation<'a> {
    pub(crate) client: &'a SyncDeviceClient,
    pub(crate) owner: u64,
    pub(crate) budget: Arc<Budget>,
    pub(crate) stop: CancellationFlag,
    ambient: cancellation::CancellationSnapshot,
}
impl SyncDeviceClient {
    pub fn reserve(
        &self,
        required: impl IntoIterator<Item = CatalogOperation>,
        options: WorkflowOptions,
        stop: CancellationFlag,
    ) -> WorkflowResult<DeviceReservation<'_>> {
        let required = requirements(required)?;
        let budget = Budget::new(options, false)?;
        budget.check(&stop)?;
        let owner = self.shared.reserve(required)?;
        Ok(DeviceReservation {
            client: self,
            owner,
            budget,
            stop,
            ambient: cancellation::capture(),
        })
    }
    pub fn retire_owned_state(
        &self,
        authorized: bool,
        stop: &CancellationFlag,
    ) -> WorkflowResult<()> {
        if !authorized {
            return Err(err(
                WorkflowErrorCode::PermissionRequired,
                "addressed device clear requires explicit authorization",
            ));
        }
        let owner = {
            let d = self.shared.lock();
            match &d.owner {
                Some(o) if !o.disposed => {
                    return Err(err(
                        WorkflowErrorCode::Reserved,
                        "live owner must retire its own state",
                    ))
                }
                Some(o) => Some(o.id),
                None => None,
            }
        };
        self.call(
            CatalogRequest::DeviceClear,
            owner,
            stop,
            None,
            CallPolicy::Retirement,
        )?
        .accepted(None, stop)?;
        Ok(())
    }
}
impl DeviceReservation<'_> {
    pub fn binding(&self) -> &BindingContext {
        self.client.binding()
    }
    pub fn snapshot(&self) -> ClientSnapshot {
        self.client.snapshot()
    }
    pub fn dispatches(&self) -> Vec<DispatchReceipt> {
        self.client.shared.journal(self.owner)
    }
    fn ambient_scope(&self) -> cancellation::Scope {
        let outer = cancellation::capture();
        let captured = self.ambient.clone();
        cancellation::Scope::enter(Arc::new(move || {
            outer.is_cancelled() || captured.is_cancelled()
        }))
    }
    pub(crate) fn check_publication(&self) -> WorkflowResult<()> {
        let _scope = self.ambient_scope();
        cancellation::check(true)?;
        self.budget.check_after_dispatch(&self.stop)?;
        cancellation::check(true)?;
        Ok(())
    }
    pub(crate) fn caller_cancelled(&self) -> bool {
        self.stop.is_cancelled()
            || crate::budget::host_call(|| self.ambient.is_cancelled()).unwrap_or(false)
    }
    pub fn try_invoke(&self, request: CatalogRequest) -> WorkflowResult<CatalogReply> {
        Ok(self.invoke_receipt(request)?.0)
    }
    pub(crate) fn invoke_receipt(
        &self,
        request: CatalogRequest,
    ) -> WorkflowResult<(CatalogReply, DispatchReceipt)> {
        let _scope = self.ambient_scope();
        cancellation::check(false)?;
        let mut outcome = self.client.call(
            request,
            Some(self.owner),
            &self.stop,
            Some(&self.budget),
            CallPolicy::Normal,
        )?;
        let value = outcome.accepted(Some(&self.budget), &self.stop)?;
        Ok((value, outcome.receipt.clone()))
    }
    pub fn delay(&self, duration: Duration) -> WorkflowResult<()> {
        if duration > Duration::from_secs(86400) {
            return Err(err(WorkflowErrorCode::InvalidPlan, "delay exceeds 24h"));
        }
        let _scope = self.ambient_scope();
        cancellation::check(false)?;
        let _claim = self.client.shared.enter_delay(self.owner)?;
        self.budget.delay(duration, &self.stop)?;
        cancellation::check(false)?;
        self.client.shared.validate_owner(self.owner)
    }
    pub fn complete(&self) -> WorkflowResult<ClientSnapshot> {
        self.client.shared.complete(self.owner)
    }
    pub fn retire_owned_state(
        &self,
        authorized: bool,
        stop: &CancellationFlag,
    ) -> WorkflowResult<()> {
        if !authorized {
            return Err(err(
                WorkflowErrorCode::PermissionRequired,
                "addressed device clear requires explicit authorization",
            ));
        }
        self.client
            .call(
                CatalogRequest::DeviceClear,
                Some(self.owner),
                stop,
                None,
                CallPolicy::Retirement,
            )?
            .accepted(None, stop)?;
        Ok(())
    }
    pub(crate) fn cleanup(
        &self,
        request: CatalogRequest,
        budget: &Arc<Budget>,
        stop: &CancellationFlag,
    ) -> WorkflowResult<Outcome> {
        // Measurement cancellation is intentionally not inherited by fresh bounded
        // cleanup. Provider/adapter run authority remains independently enforced.
        let _scope = cancellation::Scope::enter(Arc::new(|| false));
        self.client.call(
            request,
            Some(self.owner),
            stop,
            Some(budget),
            CallPolicy::FreshCleanup,
        )
    }
    pub(crate) fn dispose_snapshot(&self) -> ClientSnapshot {
        self.client.shared.dispose_owner(self.owner)
    }
    pub(crate) fn quarantine(&self) {
        self.client.shared.quarantine(self.owner)
    }
}
impl Drop for DeviceReservation<'_> {
    fn drop(&mut self) {
        self.client.shared.dispose_owner(self.owner);
    }
}
impl CatalogExecutor for DeviceReservation<'_> {
    fn invoke(&self, request: CatalogRequest) -> instrument_api::Result<CatalogReply> {
        self.try_invoke(request).map_err(WorkflowError::into_driver)
    }
}

#[cfg(feature = "async")]
pub struct AsyncDeviceReservation<'a> {
    pub(crate) client: &'a AsyncDeviceClient,
    pub(crate) owner: u64,
    pub(crate) budget: Arc<Budget>,
    pub(crate) stop: CancellationFlag,
}
#[cfg(feature = "async")]
impl AsyncDeviceClient {
    pub fn reserve(
        &self,
        required: impl IntoIterator<Item = CatalogOperation>,
        options: WorkflowOptions,
        stop: CancellationFlag,
    ) -> WorkflowResult<AsyncDeviceReservation<'_>> {
        let required = requirements(required)?;
        let budget = Budget::new(options, false)?;
        budget.check(&stop)?;
        let owner = self.shared.reserve(required)?;
        Ok(AsyncDeviceReservation {
            client: self,
            owner,
            budget,
            stop,
        })
    }
    pub async fn retire_owned_state(
        &self,
        authorized: bool,
        stop: &CancellationFlag,
    ) -> WorkflowResult<()> {
        if !authorized {
            return Err(err(
                WorkflowErrorCode::PermissionRequired,
                "addressed clear requires explicit authorization",
            ));
        }
        let owner = {
            let d = self.shared.lock();
            match &d.owner {
                Some(o) if !o.disposed => {
                    return Err(err(
                        WorkflowErrorCode::Reserved,
                        "live owner must retire its own state",
                    ))
                }
                Some(o) => Some(o.id),
                None => None,
            }
        };
        self.call(
            CatalogRequest::DeviceClear,
            owner,
            stop,
            None,
            CallPolicy::Retirement,
        )
        .await?
        .accepted(None, stop)?;
        Ok(())
    }
}
#[cfg(feature = "async")]
impl AsyncDeviceReservation<'_> {
    pub fn binding(&self) -> &BindingContext {
        self.client.binding()
    }
    pub fn snapshot(&self) -> ClientSnapshot {
        self.client.snapshot()
    }
    pub fn dispatches(&self) -> Vec<DispatchReceipt> {
        self.client.shared.journal(self.owner)
    }
    pub async fn try_invoke(&self, request: CatalogRequest) -> WorkflowResult<CatalogReply> {
        Ok(self.invoke_receipt(request).await?.0)
    }
    pub(crate) async fn invoke_receipt(
        &self,
        request: CatalogRequest,
    ) -> WorkflowResult<(CatalogReply, DispatchReceipt)> {
        let mut outcome = self
            .client
            .call(
                request,
                Some(self.owner),
                &self.stop,
                Some(&self.budget),
                CallPolicy::Normal,
            )
            .await?;
        let value = outcome.accepted(Some(&self.budget), &self.stop)?;
        Ok((value, outcome.receipt.clone()))
    }
    pub async fn delay(&self, duration: Duration) -> WorkflowResult<()> {
        if duration > Duration::from_secs(86400) {
            return Err(err(WorkflowErrorCode::InvalidPlan, "delay exceeds 24h"));
        }
        let _claim = self.client.shared.enter_delay(self.owner)?;
        self.budget.delay_async(duration, &self.stop).await?;
        self.client.shared.validate_owner(self.owner)
    }
    pub fn complete(&self) -> WorkflowResult<ClientSnapshot> {
        self.client.shared.complete(self.owner)
    }
    pub async fn retire_owned_state(
        &self,
        authorized: bool,
        stop: &CancellationFlag,
    ) -> WorkflowResult<()> {
        if !authorized {
            return Err(err(
                WorkflowErrorCode::PermissionRequired,
                "addressed clear requires explicit authorization",
            ));
        }
        self.client
            .call(
                CatalogRequest::DeviceClear,
                Some(self.owner),
                stop,
                None,
                CallPolicy::Retirement,
            )
            .await?
            .accepted(None, stop)?;
        Ok(())
    }
    pub(crate) async fn cleanup(
        &self,
        request: CatalogRequest,
        budget: &Arc<Budget>,
        stop: &CancellationFlag,
    ) -> WorkflowResult<Outcome> {
        self.client
            .call(
                request,
                Some(self.owner),
                stop,
                Some(budget),
                CallPolicy::FreshCleanup,
            )
            .await
    }
    pub(crate) fn dispose_snapshot(&self) -> ClientSnapshot {
        self.client.shared.dispose_owner(self.owner)
    }
    pub(crate) fn quarantine(&self) {
        self.client.shared.quarantine(self.owner)
    }
}
#[cfg(feature = "async")]
impl Drop for AsyncDeviceReservation<'_> {
    fn drop(&mut self) {
        self.client.shared.dispose_owner(self.owner);
    }
}
#[cfg(feature = "async")]
impl AsyncCatalogExecutor for AsyncDeviceReservation<'_> {
    fn invoke_async(
        &self,
        request: CatalogRequest,
    ) -> instrument_api::DriverFuture<'_, CatalogReply> {
        Box::pin(async move {
            self.try_invoke(request)
                .await
                .map_err(WorkflowError::into_driver)
        })
    }
}
