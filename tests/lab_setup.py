"""Build the disposable Docker configuration. Run from repository root with python -I."""
import base64
import json
import secrets
import shutil
import subprocess as sub
from pathlib import Path

w = Path('.work/cluster')
w.mkdir(parents=True, exist_ok=False)
(w/'fake-password').write_text(secrets.token_urlsafe(27))
exe = shutil.which('openssl') or r'C:\Program Files\Git\usr\bin\openssl.exe'


def ssl(*args):
    sub.run([exe, *args], cwd=w, check=True, stdout=sub.DEVNULL, stderr=sub.DEVNULL)


def certificate(folder, name, hosts):
    folder.mkdir(exist_ok=True)
    ssl('req', '-config', 'empty.cnf', '-new', '-newkey', 'rsa:2048', '-nodes', '-subj', f'/CN={name}.pai.test',
        '-keyout', str(folder.relative_to(w) / 'key.pem'), '-out', name+'.csr')
    (w/'ext.cnf').write_text('subjectAltName='+','.join('DNS:'+s for s in hosts)+'\nextendedKeyUsage=serverAuth\n')
    ssl('x509', '-req', '-in', name+'.csr', '-CA', 'ca.crt', '-CAkey', 'ca.key', '-CAcreateserial', '-days', '2',
        '-extfile', 'ext.cnf', '-out', str(folder.relative_to(w) / 'cert.pem'))


(w/'empty.cnf').write_text('[req]\ndistinguished_name=names\n[names]\n')
ssl('req', '-config', 'empty.cnf', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '3', '-addext',
    'basicConstraints=critical,CA:TRUE', '-subj', '/CN=LocalSyncLabCA', '-out', 'ca.crt', '-keyout', 'ca.key')
shared = {p: secrets.token_urlsafe(32) for p in ['ab', 'ac', 'bc']}
sub.run(['ffmpeg', '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', 'color=c=black:s=128x72:r=1', '-t',
         '6000', '-c:v', 'libx264', '-preset', 'ultrafast', '-threads', '2', str(w/'movie.mp4')], check=True)

# Test doubles exist solely inside these internal Docker networks. Never install their CA on the host.
mock_hosts = ['auth.trakt.tv', 'api.trakt.tv', 'graphql.anilist.co']
certificate(w/'mock', 'mock', mock_hosts)
nets = {k: {'internal': True} for k in ['a', 'b', 'c', 'wan', 'control']}
services = {
    'tester': {'image': 'python:3.12-slim', 'pull_policy': 'never', 'networks': ['wan', 'control'],
               'working_dir': '/lab', 'volumes': ['../../tests:/lab/tests:ro', './fake-password:/lab/.work/cluster/fake-password:ro',
                                                  './mock:/mock:ro'], 'entrypoint': ['python','-I','tests/lab_services.py','serve']}}
for s in 'abc':
    d = w/s
    for folder in ['plugin', 'media', 'keys', 'tls']:
        (d/folder).mkdir(parents=True)
    name = 'Jellyfin.Plugin.PersonalAI.dll'
    shutil.copy('src/bin/Release/net10.0/'+name, d/'plugin'/name)
    shutil.copy('meta.json', d/'plugin/meta.json')
    peers = [dict(Name=t.upper(), Url=f'https://{t}.pai.test/{t}/', Secret=shared[''.join(sorted(s+t))])
             for t in 'abc' if t != s]
    config = dict(Enabled=True, Name=s.upper(), Peers=peers,
                  Providers=dict(TraktId='fixture-client', TraktSecret='fixture-secret', AniListId='123'))
    (d/'keys/sync.json').write_text(json.dumps(config))
    if s != 'b':
        directory = d/'media/Synthetic (2026) [tmdbid-67890]'
        directory.mkdir()
        shutil.copy(w/'movie.mp4', directory/'Synthetic (2026) [tmdbid-67890].mp4')
        (directory/'movie.nfo').write_text('<movie><title>Synthetic</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">67890</uniqueid><tmdbid>67890</tmdbid></movie>')
    certificate(d/'tls', s, [f'{s}.pai.test'])
    (d/'tls/nginx.conf').write_text('''
events {}
stream {
 resolver 127.0.0.11 valid=1s ipv6=off;
 resolver_timeout 1s;
 map $ssl_preread_server_name $site {
  a.pai.test gw-a:8443;
  b.pai.test gw-b:8443;
  c.pai.test gw-c:8443;
  api.trakt.tv tester:9443;
  auth.trakt.tv tester:9443;
  graphql.anilist.co tester:9443;
  default 127.0.0.1:9;
 }
 server { listen 443; ssl_preread on; proxy_pass $site; proxy_timeout 20s; proxy_connect_timeout 3s; }
}
http {
 resolver 127.0.0.11 valid=1s ipv6=off;
 client_max_body_size 24m;
 client_body_buffer_size 24m;
 map $http_x_sync_key $legacy { "" 0; default 1; }
 map $request_body $payload { ~Token|Position|Incoming|Code|Played CLEAR; ~Nonce.*Data.*Tag WRAPPED; default EMPTY; }
 log_format secure '$ssl_protocol $uri $status legacy:$legacy payload:$payload';
 server {
   listen 8443 ssl; ssl_protocols TLSv1.3;
   ssl_certificate /tls/cert.pem;
   ssl_certificate_key /tls/key.pem;
   access_log /dev/stdout secure;
   location /SITE/ {
     set $upstream http://jf-SITE:8096;
     rewrite ^/SITE/(.*)$ /$1 break;
     proxy_pass $upstream;
     proxy_set_header Host $host;
   }
 }
 server {
   listen 8080; access_log off;
   location / { set $upstream http://jf-SITE:8096; proxy_pass $upstream; }
 }
}
'''.replace('SITE', s))
    services['jf-'+s] = {'image':'jellyfin/jellyfin:12.4', 'pull_policy':'never','networks':[s],
        'environment': {'SSL_CERT_FILE':'/trust/ca.crt','DOTNET_PROCESSOR_COUNT':'2',
                        'JELLYFIN_PERSONAL_SYNC_KEY':base64.b64encode(secrets.token_bytes(32)).decode()},
        'volumes':[f'./{s}/plugin:/config/plugins/PersonalAI_1.5.0.0', f'./{s}/keys:/config/data/personal-ai',
                   f'./{s}/media:/media:ro','./ca.crt:/trust/ca.crt:ro']}
    routes = {s:{'aliases':[f'{t}.pai.test' for t in 'abc'] + mock_hosts}, 'wan':{}}
    if s == 'b':
        routes['control'] = {'aliases':['controller-b']}
    services['gw-'+s] = {'image':'nginx:alpine','pull_policy':'never','networks':routes,
        'volumes':[f'./{s}/tls:/tls:ro'],'entrypoint':['nginx','-c','/tls/nginx.conf','-g','daemon off;']}
(w/'compose.json').write_text(json.dumps({'name':'jpsync-local-check','services':services,'networks':nets},indent=2))
print('Lab configured, internal networks only')
