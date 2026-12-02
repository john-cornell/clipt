# Clipt Sync Server — Deployment

Run entirely on the Ubuntu VPS (`your-vps.example.com`, public-facing as `sync.example.com`), over SSH. Built and tested locally first — see the test suite under `tests/` (`python -m pytest -v`).

## 1. SSH in and get the code

```bash
ssh ubuntu@your-vps.example.com
git clone --depth 1 https://github.com/john-cornell/clipt.git ~/clipt-checkout
ln -s ~/clipt-checkout/server/clipt-sync-server ~/clipt-sync-server
cd ~/clipt-sync-server
```

## 2. Install and set up a virtualenv

```bash
python3 -m venv .venv
.venv/bin/pip install -r requirements.txt
```

If `pip install` fails building `pydantic-core` from source, the box's `python3` is likely newer than what the pinned `pydantic` version has prebuilt wheels for — check `requirements.txt` here has the latest fix applied (`git pull` in `~/clipt-checkout` and retry), rather than trying to install an older Python interpreter.

## 3. Generate the bearer token

```bash
TOKEN=$(python3 -c "import secrets; print(secrets.token_urlsafe(32))")
sed -i "s/REPLACE_WITH_GENERATED_TOKEN/$TOKEN/" deploy/clipt-sync.service
echo $TOKEN
```
Save the printed value somewhere safe (password manager) now. This same token gets entered into Clipt's sync setup on every device — treat it like an API key. (If you lose it before saving it, recover it with `grep CLIPT_SYNC_TOKEN deploy/clipt-sync.service`.)

## 4. Install the systemd service

```bash
sudo cp deploy/clipt-sync.service /etc/systemd/system/clipt-sync.service
sudo systemctl daemon-reload
sudo systemctl enable --now clipt-sync
sudo systemctl status clipt-sync   # should show "active (running)"
```

## 5. DNS

Add an A record for the subdomain you're using (e.g. `sync.example.com`) pointing at this box's public IP, in whatever DNS panel manages `example.com`. Confirm it resolves (`nslookup sync.example.com` from any machine) before continuing — certbot in step 7 will fail if it isn't live yet.

## 6. Add the nginx site and rate-limit zone

```bash
sudo cp deploy/nginx-clipt-sync.conf /etc/nginx/sites-available/clipt-sync.conf
sudo ln -s /etc/nginx/sites-available/clipt-sync.conf /etc/nginx/sites-enabled/clipt-sync.conf
```

Change `server_name sync.example.com;` in the copied file to your real subdomain.

Edit `/etc/nginx/nginx.conf` and add this inside the `http {}` block (alongside any other `limit_req_zone` directives already there):
```nginx
limit_req_zone $binary_remote_addr zone=clipt_sync_zone:10m rate=5r/s;
```

Then:
```bash
sudo nginx -t
sudo systemctl reload nginx
```

## 7. Get a TLS certificate

```bash
sudo certbot --nginx -d sync.example.com
```
(Matches how the existing subdomains on this box already got their certs — no new certbot setup needed.)

## 8. Verify from any machine (not the VPS)

```bash
curl -I https://sync.example.com/kdf
# expect 401 (no token supplied) — confirms nginx + the service are both up

curl -H "Authorization: Bearer <the token from step 3>" https://sync.example.com/kdf
# expect 200 with salt + argon2 params
```

## Updating the deployed code later

```bash
ssh ubuntu@your-vps.example.com 'cd ~/clipt-checkout && git pull && cd ~/clipt-sync-server && .venv/bin/pip install -r requirements.txt && sudo systemctl restart clipt-sync'
```

The database upgrades itself on the first request after an update: new tables are created and
existing groups are copied into the version history. Nothing to run by hand.

## Version history and restore

Every upload and every delete is kept in `group_versions` (newest 50 per group, deletes keep the
content the group had). Clipt's **Restore from sync…** lists these and puts a chosen version back as
the newest one, so a group deleted or mangled on one device can be recovered. Endpoints:

- `GET /history` lists versions (no content)
- `GET /history/{group_id}/{version}` returns one version's ciphertext

## Passphrase check

`GET /key-check` / `PUT /key-check` hold one value encrypted with the sync key. The first device to
unlock sets it (write once). Every later unlock must decrypt it, so a mistyped passphrase is refused
at unlock instead of uploading groups the other devices can't read.

## Backups

The whole server state is the one SQLite file at `CLIPT_SYNC_DB_PATH`. Back it up with the online
backup command (safe while the service runs):

```bash
sqlite3 /home/ubuntu/clipt-sync-server/clipt_sync.db ".backup '/home/ubuntu/backups/clipt_sync-$(date +%F).db'"
```
