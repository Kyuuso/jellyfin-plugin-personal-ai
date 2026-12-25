"""Build the disposable Docker configuration. Run from repository root with python -I."""
import base64
import json
import os
import secrets
import shutil
import subprocess as sub
import time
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
sub.run(['ffmpeg', '-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', 'color=c=black:s=1280x720:r=1', '-t',
         '6000', '-c:v', 'libx264', '-preset', 'ultrafast', '-threads', '2', str(w/'large.mp4')], check=True)

# Test doubles exist solely inside these internal Docker networks. Never install their CA on the host.
mock_hosts = ['auth.trakt.tv', 'api.trakt.tv', 'graphql.anilist.co', 'myanimelist.net', 'api.myanimelist.net', 'seerr.pai.test']
certificate(w/'mock', 'mock', mock_hosts)
nets = {k: {'internal': True} for k in ['a', 'b', 'c', 'd', 'wan', 'control', 'controlc']}
services = {
    'tester': {'image': 'python:3.12-slim', 'pull_policy': 'never', 'networks': ['wan', 'control', 'controlc'],
               'working_dir': '/lab', 'volumes': ['../../tests:/lab/tests:ro', './fake-password:/lab/.work/cluster/fake-password:ro',
                                                  './mock:/mock:ro', './faults:/faults', './a/keys:/accounts:ro', './c/media:/replace', './c/editions:/private'], 'entrypoint': ['python','-I','tests/lab_services.py','serve']}}
(w/'load').mkdir()
(w/'faults').mkdir()
show = w/'anime/Fixture (2026) [tvdbid-77521]'
(show/'Season 01').mkdir(parents=True)
(show/'tvshow.nfo').write_text('<tvshow><title>Fixture</title><tvdbid>77521</tvdbid>'
    '<uniqueid type="tvdb" default="true">77521</uniqueid><uniqueid type="Mal">52</uniqueid>'
    '<uniqueid type="AniList">222</uniqueid></tvshow>')
episode = show/'Season 01/Fixture S01E01'
shutil.copy(w/'movie.mp4',episode.with_suffix('.mp4'))
episode.with_suffix('.nfo').write_text('<episodedetails><title>Start</title><season>1</season><episode>1</episode>'
    '<uniqueid type="tvdb" default="true">997701</uniqueid></episodedetails>')
shutil.copy(w/'movie.mp4',show/'Season 01/Fixture S01E02-E03.mp4')
# C knows which entry each of these seasons has. Nothing else in the lab uses this show.
seasons = w/'lists/Seasons (2026) [tvdbid-77522]'
for season, episodes in ((2, 2), (3, 1)):
    (seasons/f'Season 0{season}').mkdir(parents=True)
    for n in range(1, episodes+1):
        shutil.copy(w/'movie.mp4', seasons/f'Season 0{season}/Seasons S0{season}E0{n}.mp4')
(seasons/'tvshow.nfo').write_text('<tvshow><title>Seasons</title><tvdbid>77522</tvdbid>'
    '<uniqueid type="tvdb" default="true">77522</uniqueid></tvshow>')
for s in 'abcd':
    d = w/s
    for folder in ['plugin', 'media', 'keys', 'tls']:
        (d/folder).mkdir(parents=True)
    if s != 'd':
        for name in json.loads(Path('meta.json').read_text(encoding='utf-8'))['assemblies']:
            shutil.copy('src/bin/Release/net10.0/'+name, d/'plugin'/name)
        shutil.copy('meta.json', d/'plugin/meta.json')
    peers = [dict(Name=t.upper(), Url=f'https://{t}.pai.test/{t}/', Secret=shared[''.join(sorted(s+t))])
             for t in 'abc' if s != 'd' and t != s]
    config = dict(Enabled=True, Name=s.upper(), Peers=peers,
                  Providers=dict(TraktId='fixture-client', TraktSecret='fixture-secret', AniListId='123',
                      MalId='lab-mal', MalRedirectUri='http://localhost:8765/callback'),
                  Jellyfin=[dict(Name='D', Url='https://d.pai.test/d')])
    if s != 'd': (d/'keys/sync.json').write_text(json.dumps(config))
    if s == 'c':
        # Old enough to look for another, which is not possible here.
        table = d/'keys/anime-lists.json'
        table.write_text(json.dumps({'$meta': {'schema_version': '3.0.0'},
        'tvdb_show:77522:s2': {'anilist:333': {'1-2': '1-2'}}, 'tvdb_show:77522:s3': {'anilist:444': {'1-12': '1-12'}}}))
        os.utime(table, (time.time()-172800,)*2)
    if s == 'c':
        exclusive = d/'media/Remote Only (2026) [tmdbid-86753]'
        exclusive.mkdir()
        shutil.copy(w/'movie.mp4', exclusive/'Remote Only (2026) [tmdbid-86753].mp4')
        (exclusive/'movie.nfo').write_text('<movie><title>Remote Only</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">86753</uniqueid><tmdbid>86753</tmdbid></movie>')
        # Jellyfin cannot know the duration of this one.
        stream = d/'media/Stream Only (2026) [tmdbid-86755]'
        stream.mkdir()
        (stream/'Stream Only (2026) [tmdbid-86755].strm').write_text('http://127.0.0.1:9/none.mp4')
        (stream/'movie.nfo').write_text('<movie><title>Stream Only</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">86755</uniqueid><tmdbid>86755</tmdbid></movie>')
    if s != 'b':
        directory = d/'media/Synthetic (2026) [tmdbid-67890]'
        directory.mkdir()
        shutil.copy(w/'movie.mp4', directory/'Synthetic (2026) [tmdbid-67890].mp4')
        (directory/'movie.nfo').write_text('<movie><title>Synthetic</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">67890</uniqueid><tmdbid>67890</tmdbid></movie>')
    if s in 'acd':
        # A groups two files of one film as versions. C and D have a single file.
        grouped = d/'media/Versions (2026) [tmdbid-87001]'
        grouped.mkdir()
        for cut in ([' - 1080p', ' - 2160p'] if s == 'a' else ['']):
            shutil.copy(w/('large.mp4' if '2160p' in cut else 'movie.mp4'), grouped/f'Versions (2026) [tmdbid-87001]{cut}.mp4')
        (grouped/'movie.nfo').write_text('<movie><title>Versions</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">87001</uniqueid><tmdbid>87001</tmdbid></movie>')
    if s == 'd':
        grouped = d/'media/Two Cuts (2026) [tmdbid-87003]'
        grouped.mkdir()
        for cut, source in ((' - 1080p', 'movie.mp4'), (' - 2160p', 'large.mp4')):
            shutil.copy(w/source, grouped/f'Two Cuts (2026) [tmdbid-87003]{cut}.mp4')
        (grouped/'movie.nfo').write_text('<movie><title>Two Cuts</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">87003</uniqueid><tmdbid>87003</tmdbid></movie>')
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
  d.pai.test gw-d:8443;
  myanimelist.net tester:9443;
  api.myanimelist.net tester:9443;
  api.trakt.tv tester:9443;
  auth.trakt.tv tester:9443;
  graphql.anilist.co tester:9443;
  seerr.pai.test tester:9443;
  default 127.0.0.1:9;
 }
 server { listen 443; ssl_preread on; proxy_pass $site; proxy_timeout 20s; proxy_connect_timeout 3s; }
}
http {
 resolver 127.0.0.11 valid=1s ipv6=off;
 client_max_body_size 12m;
 client_body_buffer_size 12m;
 map $http_x_sync_key $legacy { "" 0; default 1; }
 # Match the entire packet. Random base64 ciphertext can contain words such as Code.
 map $request_body $payload {
   '~^[{]"Nonce":"[A-Za-z0-9+/=]+","Data":"[A-Za-z0-9+/=]+","Tag":"[A-Za-z0-9+/=]+"[}]$' WRAPPED;
   default UNEXPECTED;
 }
 log_format secure '$ssl_protocol $uri $status legacy:$legacy payload:$payload bytes:$body_bytes_sent';
 server {
   listen 8443 ssl; ssl_protocols TLSv1.3;
   ssl_certificate /tls/cert.pem;
   ssl_certificate_key /tls/key.pem;
   access_log /dev/stdout secure;
   location /SITE/ {
     set $tag '"Tag":';
     if (-f /faults$uri) { set $tag '"Discarded":'; }
     sub_filter_types application/json;
     sub_filter '"Tag":' $tag;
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
                        'PERSONAL_SYNC_KEY':base64.b64encode(secrets.token_bytes(32)).decode()},
        'volumes':[f'./{s}/plugin:/config/plugins/PersonalAI_2.1.1.0', f'./{s}/keys:/config/data/personal-ai',
                   f'./{s}/media:/media:ro','./ca.crt:/trust/ca.crt:ro']}
    if s in 'ab':
        services['jf-'+s]['environment'].update(JELLYFIN_PERSONAL_SEERR_URL='https://seerr.pai.test',
                                               PERSONAL_SEERR_KEY='fixture-seerr')
    if s == 'd':
        services['jf-d']['volumes'] = ['./d/media:/media:ro']
        services['jf-d']['environment'] = {'DOTNET_PROCESSOR_COUNT':'2'}
    elif s in 'ac':
        cut = 'Extended' if s=='a' else 'Theatrical'
        extra = d/'editions/Edition (2026) [tmdbid-86123]'
        extra.mkdir(parents=True)
        shutil.copy(w/'movie.mp4',extra/f'Edition (2026) [tmdbid-86123] - {cut}.mp4')
        (extra/'movie.nfo').write_text('<movie><title>Edition</title><year>2026</year>'
            '<uniqueid type="tmdb" default="true">86123</uniqueid><tmdbid>86123</tmdbid></movie>')
        services['jf-'+s]['volumes'].extend(['./load:/load:ro','./anime:/anime:ro',f'./{s}/editions:/editions:ro'])
        if s == 'c': services['jf-c']['volumes'].append('./lists:/lists:ro')
    elif s == 'b':
        services['jf-b']['volumes'].append('./a/media:/later:ro')
    routes = {s:{'aliases':[f'{t}.pai.test' for t in 'abcd'] + mock_hosts}, 'wan':{}}
    if s == 'b':
        routes['control'] = {'aliases':['controller-b']}
    if s == 'c':
        routes['controlc'] = {'aliases':['controller-c']}
    services['gw-'+s] = {'image':'nginx:alpine','pull_policy':'never','networks':routes,
        'volumes':[f'./{s}/tls:/tls:ro','./faults:/faults:ro'],'entrypoint':['nginx','-c','/tls/nginx.conf','-g','daemon off;']}
(w/'compose.json').write_text(json.dumps({'name':'jpsync-local-check','services':services,'networks':nets},indent=2))
print('Lab configured, internal networks only')
