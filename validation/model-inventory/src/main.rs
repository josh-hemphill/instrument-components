//! Passive descriptor inventory. Nothing in this tool opens a session.
use instrument_api::{DriverDescriptor, DriverFactory, Endpoint, MatchRule, Operation};
use instrument_driver_keysight::{
    hp3497, hp34980, hp3585, hp5334, hp_radio, qualified_scpi, source332x,
};
use instrument_driver_tektronix::{afg, tds1002};
use instrument_testkit::Script;
use std::{collections::BTreeMap, sync::Arc};

fn endpoint(scheme: &str) -> Endpoint {
    Endpoint {
        scheme: scheme.into(),
        address: "inventory-only".into(),
    }
}

// Synthetic bindings satisfy constructors only. They do not describe any bench.
fn commissioned(io: Arc<Script>) -> instrument_api::Result<Vec<DriverDescriptor>> {
    let mut factories = Vec::new();
    factories.push(
        hp3497::Factory::new(
            vec![hp3497::Binding {
                endpoint: endpoint("hpib"),
                configuration: hp3497::Configuration {
                    option001: true,
                    normal_dvm_routing_confirmed: true,
                    inputs: vec![hp3497::Input {
                        channel: 7,
                        slot: 0,
                        local: 0,
                        module: hp3497::Module::Option010,
                        compensation: hp3497::Compensation::None,
                    }],
                },
            }],
            io.clone(),
        )?
        .descriptor(),
    );
    factories.push(
        hp34980::Factory::new(
            vec![hp34980::Binding {
                endpoint: endpoint("scpi"),
                configuration: hp34980::Configuration {
                    commissioning: hp34980::Commissioning::NoAutonomousActionsConfirmed,
                    switches: vec![hp34980::SwitchChannel {
                        channel: 7,
                        slot: 1,
                        local: 1,
                        module: hp34980::Module::Hp34922A,
                    }],
                    ports: vec![
                        hp34980::DigitalPort {
                            port: 1,
                            slot: 2,
                            local: 101,
                            direction: hp34980::Direction::Input,
                        },
                        hp34980::DigitalPort {
                            port: 2,
                            slot: 2,
                            local: 102,
                            direction: hp34980::Direction::Output,
                        },
                    ],
                    clocks: vec![hp34980::ClockModule { module: 1, slot: 2 }],
                    counters: vec![hp34980::CounterChannel {
                        channel: 1,
                        slot: 2,
                        local: 301,
                    }],
                    // Expose both chassis declarations only on this inert TestKit fixture.
                    chassis_open_all_authorized: true,
                    chassis_analog_bus_open_all_authorized: true,
                },
            }],
            io.clone(),
        )?
        .descriptor(),
    );
    factories.push(
        hp3585::Factory::new(
            vec![hp3585::Binding {
                endpoint: endpoint("hpib"),
                commissioning: hp3585::Commissioning::QualifiedNativeTraceNormalModeConfirmed,
                sweep_timeout: None,
                ungated_zero_span_confirmed: true,
            }],
            io.clone(),
        )?
        .descriptor(),
    );
    for model in [hp5334::Model::Hp5334A, hp5334::Model::Hp5334B] {
        factories.push(
            hp5334::Factory::new(
                model,
                hp5334::Commissioning::NativeInternalGatingConfirmed,
                io.clone(),
            )?
            .descriptor(),
        );
    }
    for (model, firmware) in [
        (hp_radio::Model::Hp8920A, "A.18.00"),
        (hp_radio::Model::Hp8920B, "B.06.00"),
        (hp_radio::Model::Hp8921A, "A.15.00"),
    ] {
        factories.push(
            hp_radio::Factory::new(
                model,
                vec![hp_radio::Binding {
                    endpoint: endpoint("hpib"),
                    configuration: hp_radio::Configuration {
                        model,
                        firmware: firmware.into(),
                        attenuator: hp_radio::Attenuator::Electronic,
                        input_power: hp_radio::InputPower::Standard,
                        source_port: hp_radio::SourcePort::RfInOut,
                        receiver_input: hp_radio::ReceiverInput::RfInOut,
                        commissioning: hp_radio::Commissioning::Confirmed,
                    },
                }],
                io.clone(),
            )?
            .descriptor(),
        );
    }
    use qualified_scpi::{Commissioning::*, Model::*};
    for (model, commissioning) in [
        (Agilent33120A, ContinuousSine50OhmVppOutputChangesAuthorized),
        (Agilent34401A, GpibScpiConfirmed),
        (Agilent53132A, GpibScpiConfirmed),
    ] {
        factories.push(
            qualified_scpi::Factory::new(
                model,
                vec![qualified_scpi::Binding {
                    endpoint: endpoint("scpi"),
                    commissioning,
                }],
                io.clone(),
            )?
            .descriptor(),
        );
    }
    for model in [
        source332x::Model::Agilent33210A,
        source332x::Model::Agilent33220A,
    ] {
        factories.push(
            source332x::Factory::new(
                model,
                vec![source332x::Binding {
                    endpoint: endpoint("scpi"),
                    commissioning: source332x::Commissioning::NormalModeOutputProgrammingAuthorized,
                    arbitrary_option_002: false,
                }],
                io.clone(),
            )?
            .descriptor(),
        );
    }
    for model in [afg::Model::Afg3022B, afg::Model::Afg31022] {
        factories.push(
            afg::Factory::new(
                model,
                vec![afg::Binding {
                    endpoint: endpoint("scpi"),
                    commissioning: afg::Commissioning::BasicContinuousOutputProgrammingAuthorized,
                    channel: afg::Channel::Ch1,
                }],
                io.clone(),
            )?
            .descriptor(),
        );
    }
    factories.push(
        tds1002::Factory::new(
            vec![tds1002::Binding {
                endpoint: endpoint("scpi"),
                configuration: tds1002::Configuration {
                    communication_module: tds1002::CommunicationModule::Tds2Cm,
                    channel_1_probe: tds1002::Probe::X1,
                    channel_2_probe: tds1002::Probe::X1,
                    commissioning: tds1002::Commissioning::QualifiedGpibNormalModeConfirmed,
                },
            }],
            io,
        )?
        .descriptor(),
    );
    Ok(factories)
}

fn descriptors() -> Vec<(&'static str, DriverDescriptor)> {
    let io = Arc::new(Script::new([]));
    let mut factories = Vec::new();
    for build in [
        instrument_driver_keithley::sync_factories,
        instrument_driver_keysight::sync_factories,
        instrument_driver_rigol::sync_factories,
        instrument_driver_siglent::sync_factories,
        instrument_driver_tektronix::sync_factories,
    ] {
        for factory in build(io.clone(), &BTreeMap::new()).unwrap() {
            factories.push(("generated", factory.descriptor()));
        }
    }
    for descriptor in commissioned(io.clone()).unwrap() {
        factories.push(("commissioned", descriptor));
    }
    assert_eq!((io.opens(), io.closes(), io.events().len()), (0, 0, 0));
    factories
}

fn render(factories: Vec<(&str, DriverDescriptor)>) -> String {
    use std::collections::BTreeSet;
    use std::fmt::Write;
    let rules = include_str!("../rules.tsv");
    let mut expected: BTreeSet<_> = rules.lines().collect();
    assert_eq!(
        expected.len(),
        rules.lines().count(),
        "duplicate expected rule"
    );
    assert_eq!(expected.len(), 92);
    let mut rows = BTreeSet::new();
    let mut declarations = BTreeMap::new();
    for (source, d) in factories {
        assert!(
            !d.rules.is_empty() && !d.operations.is_empty(),
            "empty descriptor"
        );
        let operations = d
            .operations
            .iter()
            .map(|op| match op {
                Operation::Catalog(name) => format!("`{name:?}`"),
                other => format!("`legacy::{other:?}`"),
            })
            .collect::<Vec<_>>()
            .join(", ");
        assert!(
            declarations
                .insert((source, d.id.clone()), operations)
                .is_none(),
            "duplicate registration"
        );
        for rule in d.rules {
            let MatchRule::ExactIdentity {
                scheme,
                manufacturer,
                model,
            } = rule
            else {
                panic!("non-exact rule {rule:?}")
            };
            let key = format!("{source}\t{}\t{scheme}\t{manufacturer}\t{model}", d.id);
            assert!(
                expected.remove(key.as_str()),
                "unexpected or duplicate rule {key}"
            );
            rows.insert((manufacturer, model, scheme, source, d.id.clone()));
        }
    }
    assert!(expected.is_empty(), "missing rules {expected:?}");
    let mut page = include_str!("../intro.md").to_owned();
    for (manufacturer, model, scheme, source, id) in rows {
        writeln!(
            page,
            "| {manufacturer} | {model} | {scheme} | {source} | `{id}` | unknown | unknown |"
        )
        .unwrap();
    }
    let mut group = "";
    for ((source, id), ops) in declarations {
        if source != group {
            writeln!(page, "\n## Operations declared by {source} factories\n").unwrap();
            group = source;
        }
        writeln!(page, "- **`{id}`** — {ops}").unwrap();
    }
    page
}

fn main() {
    print!("{}", render(descriptors()));
}

#[cfg(test)]
mod tests {
    use super::*;

    fn check_page(candidate: &str) -> bool {
        candidate == render(descriptors())
    }

    #[test]
    fn stale_or_promoted_page_is_rejected() {
        let page = render(descriptors());
        for replacement in [
            "mock-verified | unknown",
            "unknown | hardware-verified",
            "stale",
        ] {
            let edited = page.replacen("unknown | unknown", replacement, 1);
            assert!(!check_page(&edited));
        }
    }

    #[test]
    fn published_inventory() {
        let data = descriptors();
        assert_eq!(
            data.iter().filter(|(kind, _)| *kind == "generated").count(),
            45
        );
        assert_eq!(data.len(), 61);
        // This descriptor is route-dependent. A switch-only fixture loses 17 operations.
        use instrument_api::catalog::CatalogOperation::*;
        let mainframe = &data
            .iter()
            .find(|(_, d)| d.id == "keysight.34980a")
            .unwrap()
            .1;
        let expected = [
            SwitchCloseChannel,
            SwitchOpenChannel,
            SwitchChannelIsClosed,
            SwitchCloseChannels,
            SwitchOpenChannels,
            SwitchChannelsAreClosed,
            SwitchOpenAll,
            SwitchOpenAllAnalogBuses,
            DeviceClear,
            ClearStatus,
            DigitalIoReadByte,
            DigitalIoWriteByte,
            DigitalIoSetClockFrequency,
            DigitalIoProgramClockFrequency,
            DigitalIoReadClockFrequency,
            DigitalIoSetClockLevel,
            DigitalIoReadClockLevel,
            DigitalIoSetClockEnabled,
            DigitalIoReadClockEnabled,
            CounterMeasureFrequencyChannel,
            CounterMeasurePeriodChannel,
            CounterMeasurePulseWidthChannel,
            CounterMeasureDutyCycleChannel,
            CounterReadTotalizeChannel,
            CounterSetInputThreshold,
        ];
        assert_eq!(
            mainframe.operations,
            expected.into_iter().map(Operation::Catalog).collect()
        );
        let page = render(data);
        assert_eq!(page.matches("| unknown | unknown |").count(), 92);
        assert!(
            check_page(include_str!("../../../docs-site/docs/model-inventory.md")),
            "regenerate the model inventory"
        );
    }

    #[test]
    #[should_panic(expected = "missing rules")]
    fn missing_factory() {
        let mut data = descriptors();
        data.pop();
        render(data);
    }

    #[test]
    #[should_panic(expected = "duplicate registration")]
    fn duplicate_factory() {
        let mut data = descriptors();
        data.push(data[0].clone());
        render(data);
    }

    #[test]
    #[should_panic(expected = "unexpected or duplicate rule")]
    fn substituted_identity() {
        let mut data = descriptors();
        let MatchRule::ExactIdentity { model, .. } = &mut data[0].1.rules[0] else {
            unreachable!()
        };
        model.push('X');
        render(data);
    }

    #[test]
    #[should_panic(expected = "empty descriptor")]
    fn empty_operations() {
        let mut data = descriptors();
        data[0].1.operations.clear();
        render(data);
    }

    #[test]
    #[should_panic(expected = "non-exact rule")]
    fn broad_rule() {
        let mut data = descriptors();
        data[0].1.rules[0] = MatchRule::StandardScpi {
            scheme: "scpi".into(),
        };
        render(data);
    }
}
