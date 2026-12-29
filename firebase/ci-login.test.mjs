import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

import { ci, login, tryOut } from './ci-login.mjs';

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

// GitHub's answer, then Google's.
const world = (google, github = { ok: true, json: async () => ({ value: 'the-proof' }) }) => {
  const asked = [];
  const answers = [github, google];
  return { asked, ask: async (url, options) => { asked.push({ url, ...options }); return answers[asked.length - 1]; } };
};

test("a job Google refuses fails with Google's reason, and without the proof", async () => {
  const refusal = { ok: false, status: 400, json: async () => ({ error: 'unauthorized_client', error_description: 'The given credential is rejected by the attribute condition.' }) };
  await assert.rejects(tryOut(login(ci, job), world(refusal).ask), (error) => {
    assert.match(error.message, /does not let this job in: The given credential is rejected by the attribute condition/);
    assert.doesNotMatch(error.message, /the-proof/);
    return true;
  });
});

test('a page in place of an answer still says who failed', async () => {
  const page = (status) => ({ ok: false, status, json: async () => JSON.parse('<html>') });
  await assert.rejects(tryOut(login(ci, job), world(page(503)).ask), /Google does not let this job in: HTTP 503/);
  const { asked, ask } = world({ ok: true }, page(403));
  await assert.rejects(tryOut(login(ci, job), ask), /GitHub does not sign who this job is: HTTP 403/);
  assert.equal(asked.length, 1);
});

test('a job Google takes goes on, having asked with the proof from GitHub', async () => {
  const { asked, ask } = world({ ok: true });
  await tryOut(login(ci, job), ask);
  assert.equal(asked[0].headers.Authorization, 'Bearer of-this-job');
  assert.equal(asked[1].url, 'https://sts.googleapis.com/v1/token');
  const { audience, subjectToken } = JSON.parse(asked[1].body);
  assert.deepEqual([audience, subjectToken], [`//iam.googleapis.com/${ci.provider}`, 'the-proof']);
});

test('a job that may not ask GitHub who it is gets no login', () => {
  assert.throws(() => login(ci, {}), /id-token: write/);
});

test('cloud.json names a workflow that is here, and its upload is for the repository with that number', () => {
  const file = ci.workflow.replace(/^[^/]+\/[^/]+\//, '').replace(/@.*$/, '');
  const workflow = readFileSync(new URL(`../${file}`, import.meta.url), 'utf8');
  assert.match(workflow, new RegExp(`if: github\\.repository_id == '${ci.repositoryId}' && github\\.ref == 'refs/heads/main'`));
});
