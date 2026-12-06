use crate::{MessageCapabilities, OpenContext, Operation, Result};
use instrument_api::{DriverError, ErrorKind};
use std::collections::BTreeSet;

/// Owned configured numeric keys. This is not observed physical installation,
/// prefixed relay identifiers, output topology, or a complete argument schema.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NumericChannelInventory(BTreeSet<u32>);
impl NumericChannelInventory {
    pub const MAX_COUNT: usize = 4096;
    pub fn new(channels: impl IntoIterator<Item = u32>) -> Result<Self> {
        let values: Vec<_> = channels.into_iter().take(Self::MAX_COUNT + 1).collect();
        let owned: BTreeSet<_> = values.iter().copied().collect();
        if values.len() > Self::MAX_COUNT || owned.len() != values.len() || owned.contains(&0) {
            return Err(DriverError::new(
                ErrorKind::InvalidArgument,
                "Numeric inventory requires at most 4096 unique positive u32 keys",
            ));
        }
        Ok(Self(owned))
    }
    pub fn channels(&self) -> &BTreeSet<u32> {
        &self.0
    }
}

/// Passive selected configuration metadata. No connector open or command preparation.
pub trait ScpiFactoryInspection {
    fn inspect_operations(
        &self,
        context: &OpenContext<'_>,
        declared: MessageCapabilities,
    ) -> Result<BTreeSet<Operation>>;
    /// None is Unknown; an owned empty inventory is known empty. Neither grants
    /// execution-mode support or verifies physical installation.
    fn inspect_numeric_channels(
        &self,
        context: &OpenContext<'_>,
        declared: MessageCapabilities,
    ) -> Result<Option<NumericChannelInventory>> {
        self.inspect_operations(context, declared)?;
        Ok(None)
    }
}
