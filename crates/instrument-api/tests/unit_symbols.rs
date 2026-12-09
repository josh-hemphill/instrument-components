use instrument_api::catalog::Unit;

#[test]
fn neutral_display_symbols_follow_the_shared_contract_without_promoting_dimensions() {
    let units = [
        Unit::Volt,
        Unit::Ampere,
        Unit::Ohm,
        Unit::Celsius,
        Unit::Kelvin,
        Unit::Temperature,
        Unit::Hertz,
        Unit::Second,
        Unit::Watt,
        Unit::Dbm,
        Unit::Count,
        Unit::Unknown,
        Unit::ConfiguredDmm,
        Unit::ConfiguredPower,
        Unit::Percent,
        Unit::PowerLineCycle,
        Unit::Division,
        Unit::Dbv,
        Unit::SpectrumLogAmplitude,
    ];
    let expected: Vec<_> = include_str!("data/unit-symbols.tsv").lines().collect();
    assert_eq!(units.len(), expected.len());
    for (unit, row) in units.into_iter().zip(expected) {
        let (name, symbol) = row.split_once('\t').unwrap();
        assert_eq!(format!("{unit:?}"), name);
        assert_eq!(unit.symbol(), symbol);
    }
    for dimension in [
        Unit::Temperature,
        Unit::ConfiguredDmm,
        Unit::ConfiguredPower,
        Unit::SpectrumLogAmplitude,
    ] {
        assert_eq!(dimension.symbol(), "Unknown");
    }
}
