using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using Wayu;

internal static class Program
{
    static int Main(string[] args)
    {
        try
        {
            if(args is ["--ptt",string name,string parent]&&int.TryParse(parent,out int pid)&&
                name.StartsWith(SarIpc.Scope()+".ptt.",StringComparison.Ordinal))
            {
                PttWorker.Run(name,pid).GetAwaiter().GetResult();return 0;
            }
            if(args is ["--uninstall"])
                return HostMaintenance.Uninstall().GetAwaiter().GetResult()?0:1;
#if WAYU_AUDIO_FIXTURE
            bool fixture=args is ["--fixture",string f]&&SarIpc.FixtureName(f);
#else
            const bool fixture=false;
#endif
            if(!fixture&&args is not ["--serve"])return 2;
            string? scope=fixture?args[1]:null;
            using var single=new Mutex(true,SarIpc.MutexName(scope),out bool first);
            if(!first)return 0;
            try
            {
                using var c=new CancellationTokenSource();

                new AudioServer(scope).Run(c.Token).GetAwaiter().GetResult();
                return 0;
            }
            finally{single.ReleaseMutex();}
        }
        catch{return 1;}
    }
}