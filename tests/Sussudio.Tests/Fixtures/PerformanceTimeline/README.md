# Performance Timeline Compatibility Fixtures

Golden 159-field timeline outputs captured from the original layered builder at
commit `cf9680b466b1419a87cf4c95dddb1a0911bbcc2c` (app DLL SHA-256
`CCE5763998D2C2E473EA8A3320566DDF03141EB01A526513BA0874E0B2F055E3`).

Each fixture pairs the minimal snapshot inputs read by the timeline builder with
its complete expected output, preserving original raw strings and nulls. Tests
invoke the live builder and compare every serialized field by name, JSON kind,
and value without regenerating fixtures.
