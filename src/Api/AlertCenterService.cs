using System.Net;
using System.Net.Mail;
using Esc.Panel.Data;

namespace Esc.Panel.Api;

internal sealed record AlertSmtpOptions(string Host,int Port,string From,string To,string? Username,string? Password);
internal sealed class AlertCenterService(MariaDbAlertStore store,AlertSmtpOptions? smtp,ILogger<AlertCenterService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            try
            {
                await store.RefreshAsync(token);
                if(smtp is not null)
                {
                    for(var i=0;i<10&&!token.IsCancellationRequested;i++)
                    {
                        var lease=await store.ClaimEmailAsync(token);if(lease is null)break;
                        var sent=false;
                        try
                        {
                            using var message=new MailMessage(smtp.From,smtp.To)
                            {
                                Subject="ESC Hosting Panel: server alert",
                                Body=$"Server: {lease.ServerId}\nReasons: {lease.ReasonCodes}\nAlert: {lease.AlertId:D}\nReview the Alert Center.",
                                IsBodyHtml=false
                            };
                            using var client=new SmtpClient(smtp.Host,smtp.Port){EnableSsl=true,UseDefaultCredentials=false,Timeout=30000};
                            if(smtp.Username is not null)client.Credentials=new NetworkCredential(smtp.Username,smtp.Password);
                            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(30));
                            await client.SendMailAsync(message,timeout.Token);sent=true;
                        }
                        catch(Exception) when(!token.IsCancellationRequested){logger.LogWarning("Alert email delivery requires review; no automatic resend.");}
                        // On shutdown a sending lease remains uncertain and will never auto replay.
                        if(!token.IsCancellationRequested)await store.CompleteEmailAsync(lease.AlertId,lease.LeaseToken,sent,token);
                    }
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){break;}
            catch(Exception){logger.LogWarning("Alert center iteration failed; inspect database availability.");}
            await Task.Delay(TimeSpan.FromSeconds(60),token);
        }
    }
}
