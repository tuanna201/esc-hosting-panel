"""Read-only HTTPS acceptance checks. Requires Python 3.10+."""
import argparse
import getpass
import http.client
import json
import re
import ssl
import sys


def check(get, enabled, admin, customer):
    def expect(path, status, token=None):
        actual, cache, data = get('/api/v1/' + path, token)
        if actual != status:
            raise ValueError(f'{path}: expected HTTP {status}, got {actual}')
        if 'no-store' not in [item.strip().lower() for item in cache.split(',')]:
            raise ValueError(f'{path}: missing Cache-Control no-store')
        return data

    for role, token in [('Admin', admin), ('Customer', customer)]:
        me = json.loads(expect('auth/me', 200, token))
        if not isinstance(me, dict) or me.get('role') != role or me.get('signInOnly') is not (not enabled):
            raise ValueError(f'Unexpected role or signInOnly for {role}')
    for path in ('admin/servers', 'admin/accounts', 'metrics/host', 'metrics/services'):
        for token in (None, customer):
            expect(path, 403, token)
        data = expect(path, 200 if enabled else 403, admin)
        if enabled and not isinstance(json.loads(data), (list, dict)):
            raise ValueError(f'{path}: expected JSON object or array')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('hostname')
    parser.add_argument('mode', choices=['pilot', 'admin'])
    args = parser.parse_args()
    if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9.-]*', args.hostname):
        parser.error('Enter only the approved DNS hostname')
    if not sys.stdin.isatty():
        parser.error('Use an interactive terminal')
    context = ssl.create_default_context()

    def get(path, token):
        conn = http.client.HTTPSConnection(args.hostname, timeout=15, context=context)
        try:
            headers = {'Authorization': 'Bearer ' + token} if token else {}
            conn.request('GET', path, headers=headers)
            response = conn.getresponse()
            return response.status, response.getheader('Cache-Control', ''), response.read(4194304)
        finally:
            conn.close()

    admin = getpass.getpass('Admin session token: ').strip()
    customer = getpass.getpass('Customer session token: ').strip()
    if not admin or not customer:
        parser.error('Both test sessions are required')
    try:
        check(get, args.mode == 'admin', admin, customer)
    except (OSError, http.client.HTTPException, ValueError) as exc:
        sys.exit(f'FAIL: {exc}' if type(exc) is ValueError else f'FAIL: {type(exc).__name__}')
    print('PASS: 14 GET checks for', args.mode)


if __name__ == '__main__':
    main()
