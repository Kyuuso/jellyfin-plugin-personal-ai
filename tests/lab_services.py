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


class Mock(http.server.BaseHTTPRequestHandler):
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
        if self.headers.get("Authorization") != "Bearer fixture-access":
            return self.send({},401)
        if self.path == '/users/settings':
            return self.send({"user":{"username":"TestTrakt","ids":{"uuid":"lab-id"}}})
        if self.path.startswith('/sync/history?'):
            return self.send([{"type":"movie","movie":{"ids":{"tmdb":67890}}}])
        if self.path.startswith('/sync/ratings?'):
            return self.send([{"type":"movie","rating":9,"movie":{"ids":{"tmdb":67890}}}])
        return self.send({},404)

    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            raw = b''
            while size := int(self.rfile.readline().strip(),16):
                raw += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
        else:
            raw = self.rfile.read(int(self.headers['Content-Length']))
        body = json.loads(raw)
        if self.path == '/' and self.headers.get('Authorization') == 'Bearer lab-ani-token':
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
        return self.send({},404)


if sys.argv[1] == "serve":
    server = http.server.ThreadingHTTPServer(('',9443),Mock)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain('/mock/cert.pem','/mock/key.pem')
    server.socket = context.wrap_socket(server.socket,server_side=True)
    server.serve_forever()

connect = socket.create_connection


def proxy(addr,*args,**kwargs):
    if addr[0]=='127.0.0.1' and 19547<=addr[1]<=19549:
        return connect((('gw-a','controller-b','gw-c')[addr[1]-19547],8080),*args,**kwargs)
    raise RuntimeError('Test client restricted to lab proxies')


socket.create_connection = proxy
f = runpy.run_path('tests/isolated_server.py')
api = f['api']


def setup(site):
    api.__globals__['BASE']='http://127.0.0.1:'+str(19547+'abc'.index(site))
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
    assert api('/AI/Sync',token=admin)['Enabled']
    assert any(p['Name']=='Jellyfin Personal Sync & AI' and p['Id'].replace('-','')=='a4198b25662f4296871be40e1fb166a1' for p in api('/Plugins',token=admin))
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
            if films:break
            time.sleep(1)
        assert films and films[0]['ProviderIds']['Tmdb']=='67890'
    print('PASS setup',site,flush=True)


if sys.argv[1] == 'setup':
    for site in 'abc': setup(site)
elif sys.argv[1] == 'wait':
    setup('b')
else:
    if sys.argv[1]=='run': sys.argv=['isolated_sync.py']
    runpy.run_path('tests/isolated_sync.py',run_name='__main__')
