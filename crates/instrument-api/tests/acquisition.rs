#[test]
fn amplitude_reply_must_match_programmed_unit_tolerance_and_positive_voltage() {
    use instrument_api::{catalog::*, ErrorKind};
    let request = CatalogRequest::FunctionGeneratorProgramAmplitude {
        value: -10.0,
        amplitude_unit: AmplitudeUnit::Dbm,
        maximum_error: 0.01,
    };
    for reading in [
        AmplitudeReading {
            value: -10.0,
            unit: AmplitudeUnit::Vrms,
        },
        AmplitudeReading {
            value: -9.9,
            unit: AmplitudeUnit::Dbm,
        },
    ] {
        assert_eq!(
            CatalogReply::Amplitude(reading)
                .validate(&request)
                .unwrap_err()
                .kind,
            ErrorKind::DriverContractViolation
        );
    }
    assert!(CatalogReply::Amplitude(AmplitudeReading {
        value: -10.0,
        unit: AmplitudeUnit::Dbm
    })
    .validate(&request)
    .is_ok());
    for unit in [AmplitudeUnit::Vpp, AmplitudeUnit::Vrms] {
        assert!(
            CatalogReply::Amplitude(AmplitudeReading { value: -1.0, unit })
                .validate(&CatalogRequest::FunctionGeneratorReadAmplitude)
                .is_err()
        );
    }
}
