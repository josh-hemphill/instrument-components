use instrument_api::{catalog::*, *};
use instrument_scpi::{
    procedural::{self, Engine, Step as MessageStep},
    *,
};
use std::{collections::BTreeSet, sync::Arc};
struct NeverOpen;
impl Connector for NeverOpen {
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        panic!("inspection opened a connector")
    }
}
struct MetadataEngine;
impl Engine for MetadataEngine {
    type Check = ();
    fn operations(&self) -> BTreeSet<Operation> {
        [
            Operation::Reset,
            Operation::Catalog(CatalogOperation::Reset),
        ]
        .into()
    }
    fn requirements(&self, _: CatalogOperation) -> MessageCapabilities {
        MessageCapabilities {
            addressed_clear: true,
            exclusive_session: true,
            ..Default::default()
        }
    }
    fn prepare(&self, _: &CatalogRequest) -> Result<Vec<MessageStep<()>>> {
        panic!("inspection prepared commands")
    }
    fn decode(&self, _: (), _: &str) -> Result<Option<CatalogReply>> {
        panic!("inspection decoded a response")
    }
}
#[test]
fn procedural_initial_inspection_shares_reset_alias_and_empty_required_rules() {
    let engine = MetadataEngine;
    assert!(
        procedural::inspect_operations(&engine, Default::default(), &BTreeSet::new())
            .unwrap()
            .is_empty()
    );
    let caps = MessageCapabilities {
        addressed_clear: true,
        exclusive_session: true,
        ..Default::default()
    };
    let expected = engine.operations();
    let inspected = procedural::inspect_operations(&engine, caps, &expected).unwrap();
    assert_eq!(expected, inspected);
    assert_eq!(
        procedural::inspect_operations(&engine, Default::default(), &expected)
            .unwrap_err()
            .kind,
        ErrorKind::UnsupportedOperation
    );
}
#[test]
fn generic_inspection_is_selected_profile_membership_with_global_declared_bound() {
    let profile = Profile::new(
        "synthetic.inspection",
        None,
        None,
        vec![Plan::new(
            CatalogOperation::Reset,
            vec![Step::write("*RST")],
        )],
    )
    .unwrap();
    let factory = ScpiFactory::new(profile, "scpi", Arc::new(NeverOpen));
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: "metadata-only".into(),
        },
        identity: Identity::default(),
    };
    let required = BTreeSet::new();
    let context = OpenContext {
        candidate: &candidate,
        ownership: ConnectionOwnership::Owned,
        required: &required,
    };
    let inspected = factory
        .inspect_operations(&context, Default::default())
        .unwrap();
    assert_eq!(inspected, factory.descriptor().operations);
    for (scheme, address) in [
        ("", "address"),
        (" ", "address"),
        ("scpi", " "),
        ("µ", "address"),
    ] {
        let invalid = Candidate {
            endpoint: Endpoint {
                scheme: scheme.into(),
                address: address.into(),
            },
            identity: Identity::default(),
        };
        let invalid_context = OpenContext {
            candidate: &invalid,
            ownership: ConnectionOwnership::Owned,
            required: &required,
        };
        assert_eq!(
            factory
                .inspect_operations(&invalid_context, Default::default())
                .unwrap_err()
                .kind,
            ErrorKind::InvalidArgument
        );
    }

    assert_eq!(
        factory
            .inspect_operations(
                &context,
                MessageCapabilities {
                    max_body_bytes: 1_000_001,
                    ..Default::default()
                }
            )
            .unwrap_err()
            .kind,
        ErrorKind::UnsupportedOperation
    );
}

#[test]
fn numeric_inventory_is_owned_bounded_and_independent_of_message_size() {
    let source = vec![1, 1_000_001, u32::MAX];
    let inventory = NumericChannelInventory::new(source.clone()).unwrap();
    assert_eq!(inventory.channels(), &source.into_iter().collect());
    assert!(NumericChannelInventory::new([])
        .unwrap()
        .channels()
        .is_empty());
    for invalid in [vec![0], vec![1, 1], (1..=4097).collect()] {
        assert_eq!(
            NumericChannelInventory::new(invalid).unwrap_err().kind,
            ErrorKind::InvalidArgument
        );
    }
    assert_eq!(
        NumericChannelInventory::new(1..=4096)
            .unwrap()
            .channels()
            .len(),
        4096
    );
}

#[test]
fn selected_generic_inventory_distinguishes_unknown_and_known_empty_without_open() {
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: "metadata-only".into(),
        },
        identity: Identity::default(),
    };
    let required = BTreeSet::new();
    let context = OpenContext {
        candidate: &candidate,
        ownership: ConnectionOwnership::Owned,
        required: &required,
    };
    for keys in [None, Some(vec![]), Some(vec![1, 1_000_001, u32::MAX])] {
        let profile = Profile::new(
            "synthetic.inventory",
            keys.clone(),
            None,
            vec![Plan::new(
                CatalogOperation::Reset,
                vec![Step::write("*RST")],
            )],
        )
        .unwrap();
        let factory = ScpiFactory::new(profile, "scpi", Arc::new(NeverOpen));
        let actual = factory
            .inspect_numeric_channels(&context, Default::default())
            .unwrap();
        assert_eq!(
            actual.map(|inventory| inventory.channels().iter().copied().collect::<Vec<_>>()),
            keys
        );
    }
}

#[cfg(feature = "async")]
#[test]
fn native_async_selected_inventory_is_passive_and_preserves_unknown_empty_and_large_keys() {
    struct NeverAsyncOpen;
    impl AsyncConnector for NeverAsyncOpen {
        fn open<'a>(&'a self, _: &'a OpenContext<'_>) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
            panic!("passive async inspection opened a connector")
        }
    }
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: "metadata-only".into(),
        },
        identity: Identity::default(),
    };
    let required = BTreeSet::new();
    let context = OpenContext {
        candidate: &candidate,
        ownership: ConnectionOwnership::Owned,
        required: &required,
    };
    for keys in [None, Some(vec![]), Some(vec![1, 1_000_001, u32::MAX])] {
        let factory = AsyncScpiFactory::new(
            Profile::new(
                "synthetic.inventory",
                keys.clone(),
                None,
                vec![Plan::new(
                    CatalogOperation::Reset,
                    vec![Step::write("*RST")],
                )],
            )
            .unwrap(),
            "scpi",
            Arc::new(NeverAsyncOpen),
        );
        let actual = factory
            .inspect_numeric_channels(&context, Default::default())
            .unwrap();
        assert_eq!(
            actual.map(|inventory| inventory.channels().iter().copied().collect::<Vec<_>>()),
            keys
        );
        assert_eq!(
            factory
                .inspect_numeric_channels(
                    &context,
                    MessageCapabilities {
                        max_body_bytes: 1_000_001,
                        ..Default::default()
                    }
                )
                .unwrap_err()
                .kind,
            ErrorKind::UnsupportedOperation
        );
    }
}
