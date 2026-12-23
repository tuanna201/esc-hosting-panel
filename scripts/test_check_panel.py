import json
import unittest

from check_panel import check


class AcceptanceTests(unittest.TestCase):
    def exercise(self, enabled, fault=None):
        calls = []

        def get(path, token):
            calls.append((path, token))
            cache = 'no-store'
            if path.endswith('/me'):
                return 200, cache, json.dumps(dict(role=token, signInOnly=not enabled))
            if fault == 'cache':
                cache = 'public'
            allowed = enabled and token == 'Admin'
            if fault == 'role' and token == 'Customer':
                allowed = True
            return (200 if allowed else 403), cache, '[]'

        check(get, enabled, 'Admin', 'Customer')
        self.assertEqual(len(set(calls)), 14)

    def test_modes(self):
        for enabled in (True, False):
            self.exercise(enabled)

    def test_detects_regressions(self):
        for fault in ('cache', 'role'):
            with self.subTest(fault=fault), self.assertRaises(ValueError):
                self.exercise(True, fault)
