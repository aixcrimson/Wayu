using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace Wayu.Tests;

public class TtsHttpBodyTests
{
    [Theory]
    [InlineData("chunked",true)]
    [InlineData("length",true)]
    [InlineData("no-final-zero",false)]
    [InlineData("truncated-chunk",false)]
    [InlineData("truncated-length",false)]
    [InlineData("close-delimited",false)]
    [InlineData("conflict",false)]
    [InlineData("reset",false)]
    public async Task ActualLocalHttpTransportDistinguishesCompleteAndTruncatedResponses(string mode,bool passes)
    {
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        using var lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(4));
        byte[] bytes="abcdefghijklmnop"u8.ToArray();
        async Task Serve()
        {
            using var peer=await listener.AcceptTcpClientAsync(lifetime.Token);
            using var stream=peer.GetStream();
            int matched=0;
            byte[] end="\r\n\r\n"u8.ToArray(),one=new byte[1];
            for(int n=0;n<16384&&matched<4;n++){
                if(await stream.ReadAsync(one,lifetime.Token)==0)return;
                matched=one[0]==end[matched]?matched+1:one[0]==end[0]?1:0;
            }
            string transfer=mode switch{
                "chunked" or "no-final-zero" or "truncated-chunk"=>"Transfer-Encoding: chunked\r\n",
                "conflict"=>"Transfer-Encoding: chunked\r\nContent-Length: 999\r\n",
                "length"=>"Content-Length: 16\r\n",
                "truncated-length" or "reset"=>"Content-Length: 19\r\n",
                _=>""
            };
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n"+transfer+"\r\n"),lifetime.Token);
            if(mode is "chunked" or "no-final-zero" or "truncated-chunk" or "conflict"){
                await stream.WriteAsync("10\r\n"u8.ToArray(),lifetime.Token);
                await stream.WriteAsync(mode=="truncated-chunk"?bytes[..7]:bytes,lifetime.Token);
                if(mode!="truncated-chunk")await stream.WriteAsync("\r\n"u8.ToArray(),lifetime.Token);
                if(mode is "chunked" or "conflict")await stream.WriteAsync("0\r\n\r\n"u8.ToArray(),lifetime.Token);
            }else await stream.WriteAsync(bytes,lifetime.Token);
            await stream.FlushAsync(lifetime.Token);
            if(mode=="reset")peer.Client.LingerState=new LingerOption(true,0);
        }
        Task served=Serve();
        using var client=new HttpClient(new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false});
        async Task<byte[]> Read()
        {
            using var response=await client.GetAsync($"http://127.0.0.1:{port}/test",HttpCompletionOption.ResponseHeadersRead,lifetime.Token);
            using var stream=new TtsHttpBody(response,await response.Content.ReadAsStreamAsync(lifetime.Token),1024);
            using var output=new MemoryStream();
            byte[] block=new byte[3];int n;
            while((n=await stream.ReadAsync(block.AsMemory(),lifetime.Token))>0)output.Write(block,0,n);
            Assert.True(stream.Complete);return output.ToArray();
        }
        try{
            if(passes)Assert.Equal(bytes,await Read());
            else await Assert.ThrowsAnyAsync<Exception>(async()=>{await Read();});
        }finally{
            lifetime.Cancel();
            try{await served;}catch(IOException) when(!passes){}catch(OperationCanceledException) when(!passes){}
        }
    }
}
