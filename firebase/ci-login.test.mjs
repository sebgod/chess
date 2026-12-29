import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

import { ci, login } from './ci-login.mjs';

const job = { ACTIONS_ID_TOKEN_REQUEST_URL: 'https://github.example/token?api-version=2.0', ACTIONS_ID_TOKEN_REQUEST_TOKEN: 'of-this-job' };

test('the job asks GitHub for a proof that only the provider in cloud.json takes', () => {
  const { audience, credential_source: source } = login(ci, job);
  assert.equal(audience, `//iam.googleapis.com/${ci.provider}`);
  assert.equal(new URL(source.url).searchParams.get('audience'), `https:${audience}`);
  assert.equal(source.headers.Authorization, 'Bearer of-this-job');
});

test('it signs in as the account in cloud.json, for ten minutes', () => {
  const { service_account_impersonation_url: url, service_account_impersonation: login10 } = login(ci, job);
  assert.ok(url.endsWith(`/serviceAccounts/${ci.serviceAccount}:generateAccessToken`), url);
  assert.equal(login10.token_lifetime_seconds, 600);
});

test('a job that may not ask GitHub who it is gets no login', () => {
  assert.throws(() => login(ci, {}), /id-token: write/);
});

test('cloud.json names a workflow that is here, and its upload is for the repository with that number', () => {
  const file = ci.workflow.replace(/^[^/]+\/[^/]+\//, '').replace(/@.*$/, '');
  const workflow = readFileSync(new URL(`../${file}`, import.meta.url), 'utf8');
  assert.match(workflow, new RegExp(`if: github\\.repository_id == '${ci.repositoryId}' && github\\.ref == 'refs/heads/main'`));
});
