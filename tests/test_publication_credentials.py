"""Legacy release credential handoff, using disposable values and no network."""
import base64
import json
import unittest
from installer_tooling.publication_storage import artifactory_authorization, cloudflare_credentials

API = 'https://frcmaven.wpi.edu/artifactory'


def exported(**values):
    return base64.b64encode(json.dumps({'artifactoryUrl': API + '/', **values}).encode()).decode()


class PublicationCredentialTests(unittest.TestCase):
    def test_access_token_and_cli_export_are_consumed_without_changing_destination(self):
        for key, value in [('ARTIFACTORY_ACCESS_TOKEN', 'test-token'),
                           ('ARTIFACTORY_CLI_SECRET', exported(accessToken='test-token')),
                           ('JF_ENV_1', exported(accessToken='test-token', user='ignored', password='ignored'))]:
            env = {key: value}
            self.assertEqual(artifactory_authorization(API, env), 'Bearer test-token')
            self.assertEqual(env, {})

    def test_cli_basic_auth_preserves_colons_in_password(self):
        env = {'ARTIFACTORY_CLI_SECRET': exported(user='release', password='test:password')}
        self.assertEqual(artifactory_authorization(API, env),
                         'Basic ' + base64.b64encode(b'release:test:password').decode())
        self.assertFalse(env)

    def test_malformed_mismatched_or_ambiguous_exports_never_leak_their_contents(self):
        cases = [
            {'ARTIFACTORY_CLI_SECRET': 'private-invalid-base64'},
            {'ARTIFACTORY_CLI_SECRET': base64.b64encode(b'{private-json').decode()},
            {'ARTIFACTORY_CLI_SECRET': exported(artifactoryUrl='https://other.example/artifactory', accessToken='private-token')},
            {'ARTIFACTORY_CLI_SECRET': exported(artifactoryUrl='https://frcmaven.wpi.edu/private:path', accessToken='private-token')},
            {'ARTIFACTORY_CLI_SECRET': exported(accessToken='private-token\r\nheader')},
            {'ARTIFACTORY_CLI_SECRET': exported(user='private:user', password='private-password')},
            {'ARTIFACTORY_CLI_SECRET': exported(user='private-user')},
            {'ARTIFACTORY_CLI_SECRET': exported(accessToken='private-token'), 'ARTIFACTORY_ACCESS_TOKEN': 'private-other'},
            {'ARTIFACTORY_CLI_SECRET': exported(accessToken='private-token'), 'JF_ENV_1': exported(accessToken='private-other')},
        ]
        for env in cases:
            with self.subTest(keys=list(env)), self.assertRaises(ValueError) as error:
                artifactory_authorization(API, env)
            self.assertNotIn('private', str(error.exception))
            self.assertFalse(env)

    def test_cloudflare_handoff_requires_the_reviewed_endpoint_and_complete_pair(self):
        endpoint = 'https://account.r2.cloudflarestorage.com'
        env = {'CLOUDFLARE_ENDPOINT': endpoint + '/', 'CLOUDFLARE_ACCESS_KEY_ID': 'test-key',
               'CLOUDFLARE_SECRET_ACCESS_KEY': 'test-secret'}
        self.assertEqual(cloudflare_credentials(endpoint, dict(env)),
                         {'aws_access_key_id': 'test-key', 'aws_secret_access_key': 'test-secret'})
        for changed, address in [(dict(env, CLOUDFLARE_SECRET_ACCESS_KEY=''), endpoint),
                                 (dict(env, AWS_ACCESS_KEY_ID='other-key'), endpoint),
                                 (dict(env), 'https://other.example'), (dict(env), None)]:
            with self.assertRaises(ValueError):
                cloudflare_credentials(address, changed)
            self.assertNotIn('CLOUDFLARE_SECRET_ACCESS_KEY', changed)
        self.assertEqual(cloudflare_credentials(endpoint, {}), {})
        self.assertEqual(cloudflare_credentials(endpoint, {'AWS_ACCESS_KEY_ID': 'scoped'}), {})
