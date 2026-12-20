import unittest
from pathlib import Path
import importlib.util

spec = importlib.util.spec_from_file_location('check_pin', Path(__file__).with_name('check_pin.py'))
check_pin = importlib.util.module_from_spec(spec)
spec.loader.exec_module(check_pin)

PIN_1690 = {'version': '516.1690', 'sha256': 'a' * 64}
PIN_1693 = {'version': '516.1693', 'sha256': 'b' * 64}


class PinChecks(unittest.TestCase):
    def test_matching_servers_pass(self):
        self.assertEqual(check_pin.check_servers(PIN_1693, dict(PIN_1693)), [])

    def test_stale_launcher_pin_fails(self):
        problems = check_pin.check_servers(PIN_1690, PIN_1693)
        self.assertEqual(len(problems), 1)
        self.assertIn('516.1690', problems[0])
        self.assertIn('516.1693', problems[0])

    def test_any_field_difference_fails(self):
        self.assertTrue(check_pin.check_servers(PIN_1693, dict(PIN_1693, sha256='c' * 64)))

    def test_pin_change_without_launcher_bump_fails(self):
        problems = check_pin.check_release(PIN_1693, PIN_1690, {'version': '2.2.0'}, {'version': '2.2.0'})
        self.assertEqual(len(problems), 1)
        self.assertIn('2.2.0', problems[0])

    def test_pin_change_with_launcher_bump_passes(self):
        self.assertEqual(check_pin.check_release(PIN_1693, PIN_1690, {'version': '2.2.1'}, {'version': '2.2.0'}), [])

    def test_unchanged_pin_needs_no_bump(self):
        self.assertEqual(check_pin.check_release(PIN_1693, dict(PIN_1693), {'version': '2.2.0'}, {'version': '2.2.0'}), [])

    def test_new_file_at_base_is_not_a_change(self):
        self.assertEqual(check_pin.check_release(PIN_1693, None, {'version': '2.2.0'}, None), [])

    def test_real_repository_pin_parses_and_names_a_516_build(self):
        import json
        pin = json.loads((check_pin.ROOT / check_pin.PIN).read_text(encoding='utf-8'))
        self.assertRegex(pin['version'], r'^516\.\d{4}$')


if __name__ == '__main__':
    unittest.main()
