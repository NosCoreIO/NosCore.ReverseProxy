using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NosCore.Packets;
using NosCore.Packets.Enumerations;
using NosCore.Packets.ServerPackets.Login;
using NosCore.ReverseProxy.Configuration;
using NosCore.ReverseProxy.I18N;
using NosCore.ReverseProxy.TcpClient;
using NosCore.ReverseProxy.TcpClientFactory;
using NosCore.Shared.Enumerations;
using NosCore.Shared.I18N;

namespace NosCore.ReverseProxy.TcpProxy
{
    public class TcpProxy : IProxy
    {
        private readonly ILogger _logger;
        private readonly ReverseProxyConfiguration _configuration;
        private readonly byte[] _packet;
        private readonly ITcpClientFactory _tcpClientFactory;
        private readonly ILogLanguageLocalizer<LogLanguageKey> _logLanguage;

        public TcpProxy(ILogger<TcpProxy> logger, ReverseProxyConfiguration configuration, ITcpClientFactory tcpClientFactory,
            ILogLanguageLocalizer<LogLanguageKey> logLanguage)
        {
            _logLanguage = logLanguage;
            _logger = logger;
            _configuration = configuration;
            _tcpClientFactory = tcpClientFactory;
            var serializer = new Serializer(new[] { typeof(FailcPacket) });
            var packetString = serializer.Serialize(new FailcPacket
            {
                Type = LoginFailType.Maintenance
            });
            _packet = Encoding.Default.GetBytes($"{packetString} ");
            for (var i = 0; i < packetString.Length; i++)
            {
                _packet[i] = Convert.ToByte(_packet[i] + 15);
            }

            _packet[^1] = 25;
        }

        internal async Task HandleClientAsync(CancellationToken stoppingToken, System.Net.Sockets.TcpClient remoteClient, ChannelConfiguration channelConfiguration)
        {
            _logger.LogTrace(_logLanguage[LogLanguageKey.PACKET_RECEIVED], remoteClient.Client.RemoteEndPoint);
            remoteClient.NoDelay = true;
            using var client = _tcpClientFactory.CreateTcpClient();
            try
            {
                var ip = (await Dns.GetHostAddressesAsync(channelConfiguration.RemoteHost ?? string.Empty, stoppingToken)).First();
                var connect = client.ConnectAsync(ip, channelConfiguration.RemotePort);
                await (_configuration.Timeout > 0
                    ? connect.WaitAsync(TimeSpan.FromMilliseconds(_configuration.Timeout), stoppingToken)
                    : connect.WaitAsync(stoppingToken));
                var serverStream = client.GetStream();
                var remoteStream = remoteClient.GetStream();

                await Task.WhenAny(remoteStream.CopyToAsync(serverStream, stoppingToken), serverStream.CopyToAsync(remoteStream, stoppingToken));
                _logger.LogDebug(_logLanguage[LogLanguageKey.DISCONNECTED], remoteClient.Client.RemoteEndPoint);
                remoteStream.Close();
                serverStream.Close();
                client.Close();
                remoteClient.Client.Close();
            }
            catch (Exception ex)
            {
                if (channelConfiguration.ServerType == ServerType.LoginServer)
                {
                    await remoteClient.Client.SendAsync(_packet, SocketFlags.None);
                    await Task.Delay(1000, stoppingToken);//this prevent sending close too fast
                    _logger.LogWarning(ex, _logLanguage[LogLanguageKey.MAINTENANCE_PACKET_SENT], remoteClient.Client.RemoteEndPoint);
                }
                else
                {
                    _logger.LogError(ex, _logLanguage[LogLanguageKey.ERROR]);
                }
            }
            finally
            {
                remoteClient.Client.Close();
            }
        }

        private async Task StartChannelAsync(CancellationToken stoppingToken, ChannelConfiguration channelConfiguration)
        {
            var server = new TcpListener(IPAddress.Any, channelConfiguration.LocalPort);
            server.Start();

            _logger.LogInformation(_logLanguage[LogLanguageKey.PROXY_STARTED], channelConfiguration.LocalPort, $"{channelConfiguration.RemoteHost}:{channelConfiguration.RemotePort}");
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var remoteClient = await server.AcceptTcpClientAsync(stoppingToken);
                    _ = HandleClientAsync(stoppingToken, remoteClient, channelConfiguration);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, _logLanguage[LogLanguageKey.ERROR]);
                }
            }

            server.Stop();
        }

        public Task Start(CancellationToken stoppingToken)
        {
            return Task.WhenAll((_configuration.Channels ?? throw new InvalidOperationException("The proxy configuration lists no channel.")).Select(s => StartChannelAsync(stoppingToken, s)));
        }
    }
}
