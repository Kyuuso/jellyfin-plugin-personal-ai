"""Inside the disconnected lab only. No live provider credentials or host ports."""
import http.server
import json
import runpy
import socket
import ssl
import sys
import time
import urllib.parse
from pathlib import Path


def written(service):
    path = Path(f"/tmp/{service}-write")
    return int(path.read_text().split()[-1]) if path.exists() else 0


class Mock(http.server.BaseHTTPRequestHandler):
    seerr_users = {}
    tickets = set()

    def seerr(self, body=None):
        if self.headers.get("X-Api-Key") != "fixture-seerr":
            return self.send({}, 401)
        path = self.path.removeprefix('/api/v1/')
        if path.startswith('user/jellyfin/'):
            guid = path.split('/')[-1]
            assert len(guid) == 32 and int(guid, 16)
            user = self.seerr_users.setdefault(guid, 12 + len(self.seerr_users))
            return self.send(dict(id=user, jellyfinUserId=guid, email='private@example.test'))
        who = int(self.headers.get("X-Api-User", "1"))
        if who not in self.seerr_users.values():
            return self.send({}, 403)
        if path == 'auth/me':
            return self.send(dict(id=who, jellyfinUserId=next(k for k,v in self.seerr_users.items() if v == who)))
        if path == f'user/{who}/quota':
            if Path('/tmp/quota-race').exists() and Path('/tmp/quota-race').read_text() == str(who):
                return self.send(dict(movie=dict(days=7, limit=2, remaining=0, restricted=True),
                                      tv=dict(days=30, limit=1, remaining=1, restricted=False)))
            return self.send(dict(movie=dict(days=7, limit=2, remaining=2, restricted=False),
                                  tv=dict(days=30, limit=1, remaining=1, restricted=False)))
        film = dict(id=42, mediaType='movie', title='Dune', releaseDate='2021-10-22')
        if path.startswith('search?'):
            term = urllib.parse.parse_qs(urllib.parse.urlsplit(path).query)['query'][0]
            return self.send(dict(totalPages=1, results=[film] if term == 'imdb:tt1160419'
                                  else [film, dict(film, id=43, releaseDate='1984-12-01')]))
        if path == 'movie/42':
            return self.send(dict(film, externalIds=dict(imdbId='tt1160419'), mediaInfo=None))
        if path in ('movie/86753', 'movie/86754', 'movie/67890'):
            return self.send(dict(id=int(path.split('/')[1]),mediaType='movie',title='Remote Only',releaseDate='2026-01-01'))
        if path == 'tv/73':
            return self.send(dict(id=73, name='Demo', seasons=[dict(seasonNumber=n,episodeCount=5) for n in (1,2)]))
        if path == 'request':
            race = Path('/tmp/quota-race')
            if race.exists() and body.get('mediaId') == 42:
                race.write_text(str(who) if not race.read_text() else 'retried')
                return self.send({},403)
            if body.get('mediaId') in (86753,86754,67890):
                with Path('/tmp/availability-posts').open('a') as log:
                    print(who, body['mediaId'], file=log)
            assert body in [dict(mediaType='movie',mediaId=42,is4k=False), dict(mediaType='tv',mediaId=73,seasons=[2],is4k=False),
                            dict(mediaType='movie',mediaId=86753,is4k=False)]
            ticket = (who,body['mediaId'])
            if ticket in self.tickets:
                return self.send({},409)
            self.tickets.add(ticket)
            return self.send(dict(id=who*100+body['mediaId'],status=1,requestedBy=dict(id=who),
                                  seasons=[dict(seasonNumber=n) for n in body.get('seasons',[])]),201)
        return self.send({},404)

    def log_message(self, *args):
        pass

    def send(self, body, status=200):
        raw = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type","application/json")
        self.send_header("Content-Length",str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        if self.path.startswith('/api/v1/'):
            return self.seerr()
        if self.headers.get("Authorization") == "Bearer fixture-mal":
            if self.path.startswith('/v2/anime/52?'):
                return self.send(dict(id=52,title='Fixture',media_type="tv",num_episodes=12,my_list_status=dict(
                    status='watching',num_episodes_watched=written('mal'))))
            if self.path.startswith('/v2/users/@me?'):
                return self.send(dict(id=987,name='TestMAL'))
            if self.path.startswith('/v2/users/@me/animelist?') and 'nsfw=true' in self.path:
                return self.send(dict(data=[dict(node=dict(id=52, media_type="tv",num_episodes=12),
                    list_status=dict(num_episodes_watched=2,score=8,status='watching'))]))
            return self.send({},404)
        if self.headers.get("Authorization") != "Bearer fixture-access":
            return self.send({},401)
        if self.path == '/users/settings':
            return self.send({"user":{"username":"TestTrakt","ids":{"uuid":"lab-id"}}})
        if self.path.startswith('/sync/history?'):
            return self.send([{"type":"movie","movie":{"ids":{"tmdb":67890}}}])
        if self.path.startswith('/sync/ratings?'):
            return self.send([{"type":"movie","rating":9,"movie":{"ids":{"tmdb":67890}}}])
        return self.send({},404)

    def do_PATCH(self):
        if self.path != '/v2/anime/52/my_list_status' or self.headers.get('Authorization')!='Bearer fixture-mal':
            return self.send({},403)
        fields = urllib.parse.parse_qs(self.rfile.read(int(self.headers['Content-Length'])).decode())
        count = int(fields['num_watched_episodes'][0])
        if fields.get('status') != ['watching'] or count not in (1,3): return self.send({},400)
        with Path('/tmp/mal-write').open('a') as log:
            print(count,file=log)
        self.send(dict(num_episodes_watched=count))

    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            raw = b''
            while size := int(self.rfile.readline().strip(),16):
                raw += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
        else:
            raw = self.rfile.read(int(self.headers['Content-Length']))
        if self.path.startswith('/api/v1/'):
            return self.seerr(json.loads(raw))
        if self.path == '/v1/oauth2/token':
            fields = urllib.parse.parse_qs(raw.decode())
            if (fields.get('code') != ['lab-code'] or fields.get('client_id') != ['lab-mal'] or
                len(fields['code_verifier'][0]) < 43 or fields.get('redirect_uri') != ['http://localhost:8765/callback']):
                return self.send({},400)
            return self.send(dict(access_token='fixture-mal',refresh_token='refresh-mal',expires_in=3600))
        body = json.loads(raw)
        if self.path == '/' and self.headers.get('Authorization') == 'Bearer lab-ani-token':
            # The entries of the seasons. They remember what they are given, and the test reads it.
            lists = Path('/tmp/ani-lists.json')
            if body.get('variables', {}).get('id') in (333, 444):
                known = json.loads(lists.read_text())
                entry, values = known[str(body['variables']['id'])], body['variables']
                if 'SaveMediaListEntry' in body['query']:
                    entry.update(progress=values['n'], status=values.get('s', entry['status']), repeat=values.get('r', entry['repeat']))
                    lists.write_text(json.dumps(known))
                    return self.send(dict(data=dict(SaveMediaListEntry=dict(progress=entry['progress']))))
                return self.send(dict(data=dict(Media=dict(episodes=entry['episodes'], format='TV', title=dict(userPreferred='Season'),
                    mediaListEntry=dict(progress=entry['progress'], status=entry['status'], repeat=entry['repeat']) if entry['status'] else None))))
            if 'SaveMediaListEntry' in body['query']:
                count = body['variables'].get('n')
                if body['variables'] != dict(id=222,n=count,s='CURRENT') or count not in (1,3):return self.send({},400)
                with Path('/tmp/ani-write').open('a') as log:
                    print(count,file=log)
                return self.send({"data":{"SaveMediaListEntry":{"progress":count}}})
            if 'mediaListEntry' in body['query']:
                return self.send({"data":{"Media":{"episodes":12,"format":"TV","title":{"userPreferred":"Fixture"},"mediaListEntry":
                    {"progress":written('ani'),"status":"CURRENT","repeat":0}}}})
            return self.send({"data":{"Viewer":{"id":123,"name":"TestAniList"}}})
        if self.headers.get('trakt-api-key') != 'fixture-client':
            return self.send({},403)
        if self.path == '/oauth/device/code':
            return self.send(dict(device_code='fixture-device',user_code='MOCK',verification_url='https://auth.trakt.tv/activate',
                                  expires_in=600,interval=5))
        if self.path == '/oauth/device/token' and body.get('code')=='fixture-device':
            return self.send(dict(access_token='fixture-access',refresh_token='fixture-refresh',expires_in=3600))
        if self.path == '/oauth/revoke':
            return self.send({})
        if self.headers.get('Authorization') != 'Bearer fixture-access':
            return self.send({},401)
        if self.path == '/scrobble/pause' and body['movie']['ids']['tmdb'] == 67890:
            with Path('/tmp/writes').open('a') as log:
                print(body['progress'],file=log)
            return self.send(dict(action='pause',progress=body['progress']))
        if self.path == '/sync/history' and body.get('movies'):
            with Path('/tmp/history').open('a') as log:
                print(body['movies'][0]['ids']['tmdb'],file=log)
            return self.send(dict(added=dict(movies=1,episodes=0)))
        return self.send({},404)


if sys.argv[1] == "serve":
    server = http.server.ThreadingHTTPServer(('',9443),Mock)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain('/mock/cert.pem','/mock/key.pem')
    server.socket = context.wrap_socket(server.socket,server_side=True)
    server.serve_forever()

connect = socket.create_connection


def proxy(addr,*args,**kwargs):
    if addr[0]=='127.0.0.1' and 19547<=addr[1]<=19550:
        return connect((('gw-a','controller-b','controller-c','gw-d')[addr[1]-19547],8080),*args,**kwargs)
    raise RuntimeError('Test client restricted to lab proxies')


socket.create_connection = proxy
f = runpy.run_path('tests/isolated_server.py')
api = f['api']


def setup(site):
    api.__globals__['BASE']='http://127.0.0.1:'+str(19547+'abcd'.index(site))
    for k in range(60):
        try:
            info=api('/System/Info/Public')
            if info.get('Version'): break
        except Exception:
            if k==59: raise
        time.sleep(1)
    assert info['Version']=='12.4.0'
    name='LocalSync-'+site
    pw=Path('.work/cluster/fake-password').read_text()
    if not info['StartupWizardCompleted']:
        api('/Startup/Configuration','POST',{'ServerName':name,'UICulture':'es','MetadataCountryCode':'ES','PreferredMetadataLanguage':'es'})
        api('/Startup/User')
        api('/Startup/User','POST',{'Name':'LabAdmin','Password':pw})
        api('/Startup/Complete','POST')
    assert api('/System/Info/Public')['ServerName']==name
    admin=api('/Users/AuthenticateByName','POST',{'Username':'LabAdmin','Pw':pw},auth=f['client'])['AccessToken']
    if site != 'd': assert api('/AI/Sync',token=admin)['Enabled']
    assert any(p['Name']=='Personal AI' and p['Id'].replace('-','')=='a4198b25662f4296871be40e1fb166a1' for p in api('/Plugins',token=admin)) == (site != 'd')
    for user in ['Test'+site]+(['Otherb'] if site=='b' else []):
        if user not in [u['Name'] for u in api('/Users',token=admin)]:
            api('/Users/New','POST',{'Name':user,'Password':pw},admin)
    if not api('/Library/VirtualFolders',token=admin):
        query=urllib.parse.urlencode(dict(name='Local',collectionType='movies',refreshLibrary='false',paths='/media'))
        api('/Library/VirtualFolders?'+query,'POST',{'LibraryOptions':{'EnableInternetProviders':False,'EnableRealtimeMonitor':False,
            'TypeOptions':[{'Type':'Movie','MetadataFetchers':[],'ImageFetchers':[]}]}},admin)
        api('/Library/Refresh','POST',token=admin)
    if site!='b':
        for k in range(40):
            films=api('/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds',token=admin)['Items']
            if any(f.get('ProviderIds',{}).get('Tmdb') == '67890' for f in films):break
            time.sleep(1)
        assert any(f.get('ProviderIds',{}).get('Tmdb') == '67890' for f in films)
    print('PASS setup',site,flush=True)


if sys.argv[1] == 'setup':
    for site in 'abcd': setup(site)
elif sys.argv[1] == 'load':
    runpy.run_path('tests/lab_load.py',run_name='__main__')
elif sys.argv[1] == 'wait':
    setup('b')
elif sys.argv[1] in ('damaged', 'restored'):
    setup('a')
    runpy.run_path('tests/isolated_sync.py',run_name='__main__')
elif sys.argv[1] == 'services_skew':
    setup('c')
    runpy.run_path('tests/isolated_sync.py',run_name='__main__')
else:
    if sys.argv[1]=='run': sys.argv=['isolated_sync.py']
    runpy.run_path('tests/isolated_sync.py',run_name='__main__')
