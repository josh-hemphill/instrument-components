#!/usr/bin/env python3
"""Validate the operation manifest with the declared JSON Schema draft.

Uses the same jsonschema==4.26.0 dependency as tools/driver-tools.
"""
import json
from pathlib import Path
from jsonschema.validators import validator_for

root = Path(__file__).resolve().parents[1]
schema = json.loads((root / 'spec/opentap-operations.schema.json').read_text())
validator = validator_for(schema)
validator.check_schema(schema)
validator(schema).validate(json.loads((root / 'spec/opentap-operations.json').read_text()))
print('PASS OpenTAP operation manifest against declared JSON Schema')
