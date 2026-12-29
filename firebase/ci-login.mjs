// Signs a GitHub Actions job in to chess's Firebase project. No key is stored for it: the job asks GitHub to sign who it is,
// and Google gives it a login of ten minutes for that, if it is the workflow and branch that `firebase.ci` in cloud.json names
// (docs/google-ops.md).
//
//   node ci-login.mjs     in a job with `id-token: write`; the steps after it are signed in
import { appendFileSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

export const { ci } = JSON.parse(readFileSync(new URL('../cloud.json', import.meta.url), 'utf8')).firebase;

// Google's form for "ask there, then trade the answer here". The Firebase CLI reads it as it reads a key file.
export function login({ provider, serviceAccount }, { ACTIONS_ID_TOKEN_REQUEST_URL: ask, ACTIONS_ID_TOKEN_REQUEST_TOKEN: token }) {
  if (!ask || !token) throw new Error('this is not a GitHub Actions job with "id-token: write"');
  const audience = `//iam.googleapis.com/${provider}`;
  return {
    type: 'external_account',
    audience,
    subject_token_type: 'urn:ietf:params:oauth:token-type:jwt',
    token_url: 'https://sts.googleapis.com/v1/token',
    service_account_impersonation_url: `https://iamcredentials.googleapis.com/v1/projects/-/serviceAccounts/${serviceAccount}:generateAccessToken`,
    service_account_impersonation: { token_lifetime_seconds: 600 },
    credential_source: {
      url: `${ask}&audience=${encodeURIComponent(`https:${audience}`)}`,
      headers: { Authorization: `Bearer ${token}` },
      format: { type: 'json', subject_token_field_name: 'value' },
    },
  };
}

// The CLI answers every refusal with "have you run firebase login?", and a stored login is not the cure. So the job asks once
// here, where Google's own reason can be read.
export async function tryOut({ audience, subject_token_type: subjectTokenType, token_url: trade, credential_source: { url, headers } }, ask = fetch) {
  const proof = await ask(url, { headers });
  if (!proof.ok) throw new Error(`GitHub does not sign who this job is: HTTP ${proof.status}`);
  const { value: subjectToken } = await proof.json();
  const answer = await ask(trade, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      grantType: 'urn:ietf:params:oauth:grant-type:token-exchange',
      requestedTokenType: 'urn:ietf:params:oauth:token-type:access_token',
      scope: 'https://www.googleapis.com/auth/cloud-platform',
      audience, subjectToken, subjectTokenType,
    }),
  });
  if (!answer.ok) {
    const { error_description: why = `HTTP ${answer.status}` } = await answer.json().catch(() => ({}));
    throw new Error(`Google does not let this job in: ${why}`);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const signIn = login(ci, process.env);
  await tryOut(signIn);
  // The runner empties this folder when the job ends.
  const file = join(process.env.RUNNER_TEMP, 'google-login.json');
  writeFileSync(file, JSON.stringify(signIn));
  appendFileSync(process.env.GITHUB_ENV, `GOOGLE_APPLICATION_CREDENTIALS=${file}\n`);
}
