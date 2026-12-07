use instrument_analysis::*;
use instrument_api::{
    catalog::{CalibratedWaveform, Quantity, SpectrumAmplitudeUnit, Unit, WaveformRepresentation},
    MeasurementStatus,
};
fn number(bits: &str) -> f64 {
    f64::from_bits(u64::from_str_radix(bits, 16).unwrap())
}
fn vectors() -> serde_json::Value {
    serde_json::from_str(include_str!("data/helper-numeric-cases.json")).unwrap()
}
fn within_ulps(actual: f64, expected: &str, id: &str) {
    assert!(
        actual.is_finite() && actual >= 0.0,
        "{id}: nonfinite/negative"
    );
    let expected = u64::from_str_radix(expected, 16).unwrap();
    assert!(
        actual.to_bits().abs_diff(expected) <= 8,
        "{id}: actual {:016x} expected {expected:016x}",
        actual.to_bits()
    );
}
#[test]
fn statistics_match_independent_rational_oracle() {
    for row in vectors()["statistics"].as_array().unwrap() {
        let id = row["id"].as_str().unwrap();
        let observations = row["inputs"].as_array().unwrap().iter().map(|v| Quantity {
            value: number(v.as_str().unwrap()),
            unit: Unit::Volt,
            status: MeasurementStatus::Valid,
        });
        let result = summarize(observations, Unit::Volt, MissingPolicy::Reject).unwrap();
        assert_eq!(
            result.mean.to_bits(),
            number(row["mean"].as_str().unwrap()).to_bits(),
            "{id} mean"
        );
        within_ulps(result.rms, row["rms"].as_str().unwrap(), id);
        within_ulps(
            result.population_standard_deviation,
            row["deviation"].as_str().unwrap(),
            id,
        );
    }
}
#[test]
fn counter_exact_wraps_match_integer_oracle() {
    for row in vectors()["counter"].as_array().unwrap() {
        let a = row["previous"].as_str().unwrap().parse().unwrap();
        let b = row["current"].as_str().unwrap().parse().unwrap();
        let width = row["width"].as_u64().unwrap() as u8;
        let wraps = if row["wraps"].as_u64().unwrap() == 0 {
            KnownWrapCount::Zero
        } else {
            KnownWrapCount::One
        };
        let result = counter_delta(a, b, width, wraps);
        if let Some(error) = row.get("error") {
            assert_eq!(
                format!("{:?}", result.unwrap_err().code),
                error.as_str().unwrap()
            );
        } else {
            assert_eq!(
                result.unwrap(),
                row["expected"].as_str().unwrap().parse::<u64>().unwrap()
            );
        }
    }
}
#[test]
fn missing_units_and_representations_are_explicit() {
    assert_eq!(
        summarize([], Unit::Volt, MissingPolicy::Reject)
            .unwrap_err()
            .code,
        AnalysisErrorCode::NoValidSamples
    );
    let invalid = Quantity {
        value: 0.0,
        unit: Unit::Volt,
        status: MeasurementStatus::Overload,
    };
    assert_eq!(
        summarize([invalid.clone()], Unit::Volt, MissingPolicy::Skip)
            .unwrap_err()
            .code,
        AnalysisErrorCode::NoValidSamples
    );
    let valid = Quantity {
        value: 2.0,
        unit: Unit::Volt,
        status: MeasurementStatus::Valid,
    };
    let result = summarize([valid, invalid], Unit::Volt, MissingPolicy::Skip).unwrap();
    assert_eq!((result.valid_count, result.skipped_count), (1, 1));
    assert_eq!(
        (
            result.mean,
            result.rms,
            result.population_standard_deviation
        ),
        (2.0, 2.0, 0.0)
    );
    assert!(summarize(
        [Quantity {
            value: 3.0,
            unit: Unit::Ampere,
            status: MeasurementStatus::Valid
        }],
        Unit::Volt,
        MissingPolicy::Skip
    )
    .is_err());
    let envelope = CalibratedWaveform {
        time_s: vec![0.0],
        volts: vec![-1.0, 1.0],
        representation: WaveformRepresentation::MinMaxEnvelope,
        envelope_bin_duration_s: Some(0.1),
    };
    assert!(summarize_point_waveform(&envelope).is_err());
    let a = CalibratedWaveform {
        time_s: vec![0.0],
        volts: vec![f64::MAX],
        representation: WaveformRepresentation::Samples,
        envelope_bin_duration_s: None,
    };
    let b = CalibratedWaveform {
        volts: vec![-f64::MAX],
        ..a.clone()
    };
    assert_eq!(
        subtract_aligned_points(&a, &b, AlignmentAssumption::DeclaredCommonTimebase)
            .unwrap_err()
            .code,
        AnalysisErrorCode::Unrepresentable
    );
}
#[test]
fn explicit_impedance_log_conversions_avoid_multiply_overflow() {
    for impedance in [f64::from_bits(1), 50.0, 75.0, 1_000_000.0, f64::MAX] {
        let voltage = dbm_to_dbv(-17.25, impedance).unwrap();
        assert_eq!(voltage.unit, SpectrumAmplitudeUnit::Dbv);
        assert!(voltage.value.is_finite());
        let power = dbv_to_dbm(voltage.value, impedance).unwrap();
        assert_eq!(power.unit, SpectrumAmplitudeUnit::Dbm);
        assert!((power.value + 17.25).abs() <= 1e-11);
    }
    assert!(dbm_to_dbv(0.0, 0.0).is_err());
    assert!(dbv_to_dbm(0.0, f64::INFINITY).is_err());
}

#[test]
fn logarithms_match_independent_one_way_references() {
    for row in vectors()["logarithms"].as_array().unwrap() {
        let level = number(row["level"].as_str().unwrap());
        let impedance = number(row["impedance"].as_str().unwrap());
        let actual = if row["direction"].as_str().unwrap() == "DbmToDbv" {
            dbm_to_dbv(level, impedance).unwrap().value
        } else {
            dbv_to_dbm(level, impedance).unwrap().value
        };
        let expected = number(row["expected"].as_str().unwrap());
        let tolerance = number(row["absoluteTolerance"].as_str().unwrap());
        assert!(actual.is_finite());
        assert!(
            (actual - expected).abs() <= tolerance,
            "{row}: actual={actual:?} expected={expected:?}"
        );
        if impedance == 1000.0 {
            assert_eq!(actual.to_bits(), level.to_bits());
        }
    }
}
#[test]
fn limits_include_skipped_inputs_and_zero_spread_is_exact() {
    let overload = Quantity {
        value: 0.0,
        unit: Unit::Volt,
        status: MeasurementStatus::Overload,
    };
    assert_eq!(
        summarize(
            std::iter::repeat_n(overload.clone(), MAXIMUM_SAMPLES),
            Unit::Volt,
            MissingPolicy::Skip
        )
        .unwrap_err()
        .code,
        AnalysisErrorCode::NoValidSamples
    );
    assert_eq!(
        summarize(
            std::iter::repeat_n(overload, MAXIMUM_SAMPLES + 1),
            Unit::Volt,
            MissingPolicy::Skip
        )
        .unwrap_err()
        .code,
        AnalysisErrorCode::InvalidInput
    );
    let zero = Quantity {
        value: 0.0,
        unit: Unit::Volt,
        status: MeasurementStatus::Valid,
    };
    let maximum = summarize(
        std::iter::repeat_n(zero, MAXIMUM_SAMPLES),
        Unit::Volt,
        MissingPolicy::Reject,
    )
    .unwrap();
    assert_eq!(maximum.valid_count, MAXIMUM_SAMPLES);
    assert_eq!(maximum.population_standard_deviation.to_bits(), 0);
    for value in [17.0, -17.0, f64::from_bits(1), f64::MAX] {
        let q = Quantity {
            value,
            unit: Unit::Volt,
            status: MeasurementStatus::Valid,
        };
        assert_eq!(
            summarize(std::iter::repeat_n(q, 3), Unit::Volt, MissingPolicy::Reject)
                .unwrap()
                .population_standard_deviation
                .to_bits(),
            0
        );
    }
}
#[test]
fn aligned_point_copy_requires_equal_valid_axes() {
    let a = CalibratedWaveform {
        time_s: vec![0.0, 1.0],
        volts: vec![2.0, 4.0],
        representation: WaveformRepresentation::Samples,
        envelope_bin_duration_s: None,
    };
    let mut b = CalibratedWaveform {
        volts: vec![1.0, 2.0],
        ..a.clone()
    };
    let result =
        subtract_aligned_points(&a, &b, AlignmentAssumption::DeclaredCommonTimebase).unwrap();
    b.time_s[1] = 2.0;
    assert_eq!(result.time_s, vec![0.0, 1.0]);
    assert_eq!(result.volts, vec![1.0, 2.0]);
    assert!(subtract_aligned_points(&a, &b, AlignmentAssumption::DeclaredCommonTimebase).is_err());
    b.time_s[1] = 0.0;
    assert!(subtract_aligned_points(&a, &b, AlignmentAssumption::DeclaredCommonTimebase).is_err());
}
