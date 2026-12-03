using System.Text;
using ShiroBot.Model.Telegram;
using ShiroBot.SDK.Models;
using ShiroBot.TgOfficialAdapter.Mtproto;
using ShiroBot.TgOfficialAdapter.Mtproto.Services;
using TL;
using Channel = TL.Channel;
using User = TL.User;

// 离线验证 MTProto 连接方式：不连接 Telegram，只检查映射、编码、持久化和本机媒体服务。
internal static class MtprotoCoverage
{
    public static async Task RunAsync()
    {
        // 离线验证：不连接 Telegram，只检查映射、编码和持久化。真实收发需要 API ID/Hash 和 Bot Token，见 README。
        var failures = 0;
        var total = 0;

        void Check(bool condition, string name)
        {
            total++;
            if (condition) return;
            failures++;
            Console.Error.WriteLine("FAIL: " + name);
        }

        async Task Run(string name, Func<Task> test)
        {
            try { await test(); }
            catch (Exception ex)
            {
                total++;
                failures++;
                Console.Error.WriteLine($"FAIL: {name} threw {ex.GetType().Name}: {ex.Message}");
            }
        }

        Task Sync(string name, Action test) => Run(name, () => { test(); return Task.CompletedTask; });

        var alice = new User { id = 1001, access_hash = 77, first_name = "Alice", username = "alice_tg" };
        var group = new Channel { id = 2002, access_hash = 88, title = "Test Group", flags = Channel.Flags.megagroup | Channel.Flags.has_access_hash };
        var groupChatId = TelegramChatIds.ToChatId(TelegramPeerKind.Channel, group.id);

        await Sync("button codec", () =>
        {
            var encoded = ButtonCodec.Encode("btn", "payload:1");
            Check(ButtonCodec.Decode(encoded) == ("btn", "payload:1"), "button codec round trip");
            Check(Encoding.UTF8.GetByteCount(encoded) <= 64, "button codec fits callback data");
        });

        await Sync("media ref", () =>
        {
            var media = new MediaRef(MediaRef.DocumentKind, 5, 6, [1, 2, 3], 4, 1234, groupChatId, 42, "a b.zip", "application/zip", null);
            var decoded = MediaRef.Decode(media.Encode());
            Check(MediaRef.IsRef(media.Encode()), "media ref scheme");
            Check(decoded.Id == 5 && decoded.AccessHash == 6 && decoded.FileReference.SequenceEqual(new byte[] { 1, 2, 3 })
                  && decoded.ChatId == groupChatId && decoded.MessageId == 42 && decoded.FileName == "a b.zip", "media ref round trip");
            Check(decoded.Location() is InputDocumentFileLocation { id: 5, access_hash: 6 }, "media ref document location");
            Check(decoded.InputMedia() is InputMediaDocument { id: InputDocument { id: 5 } }, "media ref resend");
        });

        await Sync("peer store", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"shirobot-mtproto-peers-{Guid.NewGuid():N}.json");
            try
            {
                var store = new PeerStore(path);
                store.Collect([alice]);
                store.Collect([group]);
                // min 对象不能覆盖已有的完整 access_hash
                store.Collect([new User { id = 1001, access_hash = 0, first_name = "Alice", flags = User.Flags.min }]);
                Check(store.InputPeer(1001) is InputPeerUser { user_id: 1001, access_hash: 77 }, "user input peer keeps full hash");
                Check(store.InputPeer(groupChatId) is InputPeerChannel { channel_id: 2002, access_hash: 88 }, "channel input peer");
                Check(store.InputPeer(-3003) is InputPeerChat { chat_id: 3003 }, "basic group input peer");
                Check(store.TryResolveUsername("@alice_tg", out var resolved) && resolved == 1001, "username lookup");
                store.SaveIfDirty();

                var reloaded = new PeerStore(path);
                Check(reloaded.InputPeer(1001) is InputPeerUser { access_hash: 77 }, "peer store reload user");
                Check(reloaded.InputPeer(groupChatId) is InputPeerChannel { access_hash: 88 }, "peer store reload channel");
                var unknown = false;
                try { reloaded.InputPeer(999); }
                catch (InvalidOperationException) { unknown = true; }
                Check(unknown, "unknown user has no input peer");
            }
            finally
            {
                File.Delete(path);
            }
        });

        await Sync("chat ids", () =>
        {
            Check(PeerStore.ChatId(new PeerUser { user_id = 5 }) == 5, "user chat id");
            Check(PeerStore.ChatId(new PeerChat { chat_id = 5 }) == -5, "basic group chat id");
            Check(PeerStore.ChatId(new PeerChannel { channel_id = 5 }) == -1_000_000_000_005, "channel chat id");
            Check(MtprotoMapper.ParseChannelId("-1000000002002:7") == (-1_000_000_002_002, 7), "topic channel id");
        });

        await Sync("proxy", () =>
        {
            Check(ProxyConnector.IsMtProxy("https://t.me/proxy?server=1.2.3.4&port=443&secret=ee00"), "t.me proxy is MTProxy");
            Check(ProxyConnector.IsMtProxy("tg://proxy?server=1.2.3.4&port=443&secret=dd00"), "tg proxy is MTProxy");
            Check(!ProxyConnector.IsMtProxy("socks5://127.0.0.1:7891"), "socks is not MTProxy");
            ProxyConnector.Parse("socks5://user:pass@127.0.0.1:7891");
            ProxyConnector.Parse("http://127.0.0.1:7890");
            var rejected = false;
            try { ProxyConnector.Parse("ftp://127.0.0.1:21"); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "unsupported proxy scheme rejected");
        });

        await Run("resource reader", async () =>
        {
            using var http = new HttpClient();
            var file = await ResourceReader.ReadAsync("base64://" + Convert.ToBase64String("hello"u8.ToArray()), "hi.txt", http, default);
            try
            {
                Check(file.Length == 5 && file.FileName == "hi.txt", "base64 resource");
                await using var stream = file.OpenRead();
                using var reader = new StreamReader(stream);
                Check(await reader.ReadToEndAsync() == "hello", "base64 resource content");
            }
            finally
            {
                file.Discard();
            }
            Check(MimeTypes.Of("x.mp4") == "video/mp4" && MimeTypes.Of("x.unknown") == "application/octet-stream", "mime types");
        });

        await Run("resource sniffing", async () =>
        {
            using var http = new HttpClient();
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D];
            var file = await ResourceReader.ReadAsync("base64://" + Convert.ToBase64String(png), null, http, default);
            file.Discard();
            Check(file.FileName == "upload.png" && MimeTypes.Of(file.FileName) == "image/png", "base64 image without name gets .png");
            byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10];
            file = await ResourceReader.ReadAsync("data:application/octet-stream;base64," + Convert.ToBase64String(jpeg), "pic", http, default);
            file.Discard();
            Check(file.FileName == "pic.jpg", "extensionless name gets .jpg");
            file = await ResourceReader.ReadAsync("base64://" + Convert.ToBase64String(jpeg), "keep.txt", http, default);
            file.Discard();
            Check(file.FileName == "keep.txt", "known extension is kept");
            Check(MimeTypes.Sniff([0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m']) == ".mp4" && MimeTypes.Sniff("GIF89a"u8) == ".gif" && MimeTypes.Sniff("hello"u8) is null, "sniff formats");
        });

        await Run("media server", async () =>
        {
            var cache = Path.Combine(Path.GetTempPath(), $"shirobot-mtproto-media-{Guid.NewGuid():N}.jpg");
            await File.WriteAllBytesAsync(cache, [0xFF, 0xD8, 0xFF, 1, 2, 3]);
            var downloads = 0;
            await using var server = MediaServer.Start((_, _) => { Interlocked.Increment(ref downloads); return Task.FromResult(cache); }, _ => { });
            try
            {
                var media = new MediaRef(MediaRef.PhotoKind, 99, 1, [7], 1, 6, groupChatId, 5);
                var url = server.UrlFor(media);
                Check(url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "media url is local http");
                Check(server.TryParse(url, out var parsed) && parsed.Id == 99 && parsed.MessageId == 5, "media url round trip");
                using var http = new HttpClient();
                using var response = await http.GetAsync(url);
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "image/jpeg", "media server serves image");
                Check((await response.Content.ReadAsByteArrayAsync()).Length == 6 && downloads == 1, "media server content");
                var wrongSecret = new Uri(url).GetLeftPart(UriPartial.Authority) + "/00000000000000000000000000000000/x/y";
                Check((await http.GetAsync(wrongSecret)).StatusCode == System.Net.HttpStatusCode.NotFound, "wrong secret is 404");
                Check(!server.TryParse("https://example.com/a.jpg", out _), "foreign url not parsed");

                var urlMapper = new MtprotoMapper(new PeerStore()) { MediaUrl = server.UrlFor };
                var segments = urlMapper.ToSegments(new Message
                {
                    id = 5, peer_id = new PeerChannel { channel_id = group.id },
                    media = new MessageMediaPhoto { photo = new Photo { id = 99, access_hash = 1, file_reference = [7], dc_id = 1, sizes = [] } }
                }, groupChatId);
                Check(segments.OfType<ImageSegment>().Single() is { } image && image.Uri.StartsWith("http://127.0.0.1:") && MediaRef.IsRef(image.ResourceId!),
                    "received image has http uri and tgmt resource id");
            }
            finally
            {
                File.Delete(cache);
            }
        });

        await Sync("tl json", () =>
        {
            var json = TlJson.ToElement(new Message { id = 9, message = "hi", flags = Message.Flags.out_, date = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) });
            Check(json.GetProperty("_").GetString() == "Message", "tl json type name");
            Check(json.GetProperty("id").GetInt32() == 9 && json.GetProperty("message").GetString() == "hi", "tl json fields");
            Check(json.GetProperty("flags").EnumerateArray().Any(f => f.GetString() == "out_"), "tl json flags");
        });

        var peers = new PeerStore();
        peers.Collect([alice, new User { id = 4242, access_hash = 1, first_name = "Shiro", username = "shiro_bot", flags = User.Flags.bot }]);
        peers.Collect([group]);
        var mapper = new MtprotoMapper(peers) { SelfId = "4242" };

        await Sync("mapper message", () =>
        {
            const string text = "hi @shiro_bot and Alice!";
            var message = new Message
            {
                id = 10, peer_id = new PeerChannel { channel_id = group.id }, from_id = new PeerUser { user_id = alice.id },
                date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), message = text,
                entities =
                [
                    new MessageEntityMention { offset = 3, length = 10 },
                    new MessageEntityMentionName { offset = 18, length = 5, user_id = alice.id },
                    new MessageEntityBold { offset = 0, length = 2 }
                ],
                reply_to = new MessageReplyHeader { reply_to_msg_id = 8, flags = MessageReplyHeader.Flags.has_reply_to_msg_id },
                media = new MessageMediaDocument
                {
                    document = new Document
                    {
                        id = 77, access_hash = 3, file_reference = [9], dc_id = 2, size = 3_000_000_000, mime_type = "application/zip",
                        attributes = [new DocumentAttributeFilename { file_name = "big.zip" }]
                    }
                }
            };
            var e = mapper.ToMessageEvent(message);
            Check(e.Channel.Id == groupChatId.ToString() && e.Channel.Type == ChannelType.Group && e.Channel.Name == "Test Group", "message channel");
            Check(e.Sender.Id == "1001" && e.Sender.Name == "Alice", "message sender");
            Check(e.Segments[0] is QuoteSegment { MessageId: "8" }, "message quote");
            Check(e.HasMention("4242"), "@username mention resolved to bot id");
            Check(e.Segments.OfType<MentionSegment>().Any(m => m.UserId == "1001"), "text mention");
            Check(e.Segments.OfType<RawSegment>().Any(r => r.Kind == TelegramSegmentKinds.FormattedText), "formatted text raw segment");
            var file = e.Segments.OfType<ShiroBot.SDK.Models.FileSegment>().Single();
            Check(file.FileName == "big.zip" && file.FileSize == 3_000_000_000 && MediaRef.Decode(file.ResourceId!).MessageId == 10, "large file segment");
            Check(e.Raw is TelegramMessage { JsonFormat: TelegramJsonFormat.Mtproto, From.UserId: 1001 }, "platform message");
            Check(!mapper.MessageChannels.TryGet("10", out _), "channel messages are not cached for deletes");
        });

        await Sync("mapper topic", () =>
        {
            var message = new Message
            {
                id = 12, peer_id = new PeerChannel { channel_id = group.id }, from_id = new PeerUser { user_id = alice.id }, message = "x",
                reply_to = new MessageReplyHeader
                {
                    reply_to_msg_id = 5, flags = MessageReplyHeader.Flags.forum_topic | MessageReplyHeader.Flags.has_reply_to_msg_id
                }
            };
            var e = mapper.ToMessageEvent(message);
            Check(e.Channel.Id == $"{groupChatId}:5" && e.Channel.Type == ChannelType.Thread, "topic channel");
            Check(!e.Segments.OfType<QuoteSegment>().Any(), "topic root is not a quote");
        });

        var events = new EventService(mapper, () => null);

        await Sync("events", () =>
        {
            var direct = events.Map(new UpdateNewMessage { message = new Message { id = 20, peer_id = new PeerUser { user_id = alice.id }, message = "yo" } }).Single();
            Check(direct is MessageEvent { Channel.Type: ChannelType.Direct, MessageId: "20" }, "private message event");

            var deleted = events.Map(new UpdateDeleteMessages { messages = [20, 21] }).ToArray();
            Check(deleted is [MessageDeletedEvent { MessageId: "20", Channel.Id: "1001" }], "delete uses remembered channel");

            var outgoing = events.Map(new UpdateNewMessage
                { message = new Message { id = 22, peer_id = new PeerUser { user_id = alice.id }, flags = Message.Flags.out_, message = "self" } });
            Check(!outgoing.Any(), "outgoing message is not an event");

            var joined = events.Map(new UpdateNewChannelMessage
            {
                message = new TL.MessageService
                {
                    id = 23, peer_id = new PeerChannel { channel_id = group.id }, from_id = new PeerUser { user_id = 1 },
                    action = new MessageActionChatAddUser { users = [alice.id] }
                }
            }).Single();
            Check(joined is MemberJoinedEvent { UserId: "1001", OperatorId: "1" }, "member joined event");

            var callback = events.Map(new UpdateBotCallbackQuery
            {
                query_id = 555, user_id = alice.id, peer = new PeerChannel { channel_id = group.id }, msg_id = 30,
                data = Encoding.UTF8.GetBytes(ButtonCodec.Encode("ok", "42"))
            }).Single();
            Check(callback is InteractionEvent { InteractionId: "555", ButtonId: "ok", Data: "42", MessageId: "30", User.Id: "1001" }, "callback event");

            var reaction = events.Map(new UpdateBotMessageReaction
            {
                peer = new PeerChannel { channel_id = group.id }, msg_id = 30, actor = new PeerUser { user_id = alice.id },
                old_reactions = [new TL.ReactionEmoji { emoticon = "👍" }], new_reactions = [new TL.ReactionEmoji { emoticon = "❤" }]
            }).ToArray();
            Check(reaction.Length == 2 && reaction.OfType<MessageReactionEvent>().Count(r => r.IsAdded) == 1, "reaction diff");

            var member = events.Map(new UpdateChannelParticipant
            {
                channel_id = group.id, user_id = alice.id, actor_id = 1, new_participant = new ChannelParticipantAdmin { user_id = alice.id, rank = "mod" }
            }).Single();
            Check(member is PlatformEvent
            {
                Kind: TelegramEventKinds.ChatMemberUpdated,
                Raw: TelegramChatMemberUpdated { OldMember.Status: TelegramMemberStatus.Left, NewMember: { Status: TelegramMemberStatus.Administrator, CustomTitle: "mod" } }
            }, "chat member updated");

            Check(!events.Map(new UpdateReadChannelInbox()).Any(), "noisy updates ignored");
            Check(events.Map(new UpdateBotStopped { user_id = alice.id }).Single() is PlatformEvent { Kind: "UpdateBotStopped" }, "unknown update forwarded");
        });

        await Sync("rights", () =>
        {
            var banned = Rights.ToBanned(new TelegramChatPermissions { CanSendMessages = false, CanSendPolls = true });
            Check(banned.flags == ChatBannedRights.Flags.send_plain, "permissions to banned rights");
            var back = Rights.ToPermissions(banned);
            Check(back.CanSendMessages == false && back.CanSendPhotos == true, "banned rights to permissions");
            var admin = Rights.ToAdminRights(Rights.ToAdmin(new TelegramAdminRights { CanDeleteMessages = true, CanPinMessages = true }));
            Check(admin.CanDeleteMessages && admin.CanPinMessages && !admin.CanPromoteMembers, "admin rights round trip");
        });

        await Sync("message assessment", () =>
        {
            // 纯文本和资源段不需要连接，Markdown 才需要客户端解析实体。
            var service = new ShiroBot.TgOfficialAdapter.Mtproto.Services.MessageService(null!, mapper);
            var channel = ShiroBot.SDK.Models.Channel.Direct("1001");
            Check(service.AssessMessage(channel, new OutgoingMessage { Segments = [new TextSegment("hi")] }).IsSupported, "plain text supported");
            Check(service.AssessMessage(channel, new OutgoingMessage { Segments = [new TextSegment("x"), new ImageSegment("https://example.com/a.png")] }).IsSupported,
                "text with image supported");
            Check(!service.AssessMessage(channel, new OutgoingMessage
            {
                Segments = [new ImageSegment("https://example.com/a.png"), new ImageSegment("https://example.com/b.png")]
            }).IsSupported, "two media rejected");
            Check(!service.AssessMessage(channel, new OutgoingMessage { Segments = [new TextSegment(new string('a', 4097))] }).IsSupported, "long text rejected");
            Check(service.GetFileCapabilities(channel).CanUpload, "file upload capability");
        });

        await Sync("reconnect backoff", () =>
        {
            Check(MtprotoRuntime.ReconnectDelay(0) == TimeSpan.FromSeconds(5), "first reconnect after 5s");
            Check(MtprotoRuntime.ReconnectDelay(3) == TimeSpan.FromSeconds(40), "reconnect backoff doubles");
            Check(MtprotoRuntime.ReconnectDelay(20) == TimeSpan.FromMinutes(5), "reconnect backoff capped");
        });

        // ─── hybrid：Bot API file_id → MTProto 文档位置 ───
        static string FileId(int type, int dc, byte[]? reference, long id, long hash)
        {
            var bytes = new List<byte>();
            bytes.AddRange(BitConverter.GetBytes(type | (reference is null ? 0 : 1 << 25)));
            bytes.AddRange(BitConverter.GetBytes(dc));
            if (reference is not null)
            {
                bytes.Add((byte)reference.Length);
                bytes.AddRange(reference);
                var padding = (4 - (1 + reference.Length) % 4) % 4;
                for (var i = 0; i < padding; i++) bytes.Add(0);
            }
            bytes.AddRange(BitConverter.GetBytes(id));
            bytes.AddRange(BitConverter.GetBytes(hash));
            bytes.Add(53); // sub_version
            bytes.Add(4); // version
            return Convert.ToBase64String(BotApiFileId.RleEncode([.. bytes])).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        byte[] fileReference = [1, 0, 0, 0, 7, 200, 9];
        var decoded = BotApiFileId.ToMediaRef(FileId(5, 4, fileReference, 5_000_000_123L, -77L), "big.mkv", 900_000_000, "video/x-matroska");
        Check(decoded is { Kind: MediaRef.DocumentKind, Id: 5_000_000_123L, AccessHash: -77L, DcId: 4, Size: 900_000_000, FileName: "big.mkv" }
              && decoded.FileReference.SequenceEqual(fileReference), "file_id with file_reference decodes to document location");
        Check(BotApiFileId.ToMediaRef(FileId(4, 2, null, 42, 43)) is { Id: 42, AccessHash: 43, DcId: 2, FileReference.Length: 0 },
            "file_id without file_reference decodes");
        Check(BotApiFileId.ToMediaRef(FileId(2, 1, null, 1, 2)) is null, "photo file_id is left to Bot API");
        Check(BotApiFileId.ToMediaRef("not a file id!") is null && BotApiFileId.ToMediaRef("AAAA") is null, "garbage file_id rejected");
        Check(BotApiFileId.RleDecode(BotApiFileId.RleEncode([0, 0, 0, 5, 0, 6])).SequenceEqual(new byte[] { 0, 0, 0, 5, 0, 6 }), "file_id RLE round trip");

        Check(MtprotoFileTransport.ReplyTo(new LargeFileMessage(1, null, null, OutgoingMediaKind.Video, null, null, null)) is null, "no reply target");
        Check(MtprotoFileTransport.ReplyTo(new LargeFileMessage(1, 9, null, OutgoingMediaKind.Video, null, null, null))
                is InputReplyToMessage { reply_to_msg_id: 9, top_msg_id: 9 } topic && topic.flags.HasFlag(InputReplyToMessage.Flags.has_top_msg_id),
            "large file goes into forum topic");
        Check(MtprotoFileTransport.ReplyTo(new LargeFileMessage(1, 9, 30, OutgoingMediaKind.Video, null, null, null))
                is InputReplyToMessage { reply_to_msg_id: 30, top_msg_id: 9 }, "large file replies inside topic");
        Check(MtprotoFileTransport.Keyboard([[new LargeFileButton("a", "https://x", null), new LargeFileButton("b", null, "sb:x")]])
                is ReplyInlineMarkup { rows: [{ buttons: [{ type: InlineButtonTypeUrl { url: "https://x" } }, { type: InlineButtonTypeCallback }] }] },
            "large file keeps inline keyboard");
        Check(MtprotoFileTransport.SentMessage(new UpdateShortSentMessage { id = 77, date = DateTime.UnixEpoch }).MessageId == 77,
            "short sent message id");
        Check(MtprotoFileTransport.SentMessage(new Updates { updates = [new UpdateNewChannelMessage { message = new Message { id = 88 } }], users = [], chats = [] })
            .MessageId == 88, "channel sent message id");

        Check(MtprotoFileTransport.IsRoutine("             → RpcError 303 USER_MIGRATE_1           #2106")
              && !MtprotoFileTransport.IsRoutine("RpcError 400 CHANNEL_INVALID"), "file channel hides routine DC migration");
        // ─── MP4 时长和尺寸：MTProto 上传视频时要自己填 ───
        static byte[] Box(string type, params byte[][] content)
        {
            var body = content.SelectMany(part => part).ToArray();
            var header = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(body.Length + 8));
            Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
            return [.. header, .. body];
        }
        static byte[] U32(uint value) { var b = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, value); return b; }
        static byte[] Mvhd(uint timescale, uint duration) => Box("mvhd", [0, 0, 0, 0], U32(0), U32(0), U32(timescale), U32(duration), new byte[80]);
        static byte[] Tkhd(int width, int height) => Box("tkhd", [0, 0, 0, 3], U32(0), U32(0), U32(1), U32(0), U32(0), new byte[8],
            new byte[8], new byte[36], U32((uint)width << 16), U32((uint)height << 16));
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom"), U32(512));
        var moov = Box("moov", Mvhd(1000, 35_000), Box("trak", Tkhd(0, 0)), Box("trak", Tkhd(1280, 720)));
        var mdat = Box("mdat", new byte[1000]);
        Check(Mp4Info.Read(new MemoryStream([.. ftyp, .. moov, .. mdat])) == (35.0, 1280, 720), "mp4 duration and video size (moov first, audio track first)");
        Check(Mp4Info.Read(new MemoryStream([.. ftyp, .. mdat, .. moov])) == (35.0, 1280, 720), "mp4 info when moov is at the end");
        Check(Mp4Info.Read(new MemoryStream(Encoding.ASCII.GetBytes("not a video at all, just text"))) is null
              && Mp4Info.Read(new MemoryStream([.. ftyp, .. Box("moov", Box("trak", Tkhd(640, 360)))])) is null, "non-mp4 yields no info");
        var uploadedVideo = MtprotoSession.UploadedDocument(OutgoingMediaKind.Video, new InputFile(), "v.mp4", "video/mp4", null, false, (35.0, 1280, 720));
        Check(uploadedVideo.attributes.OfType<DocumentAttributeVideo>().Single() is { duration: 35.0, w: 1280, h: 720 } attribute
              && attribute.flags.HasFlag(DocumentAttributeVideo.Flags.supports_streaming), "uploaded video carries duration and size");

        var hybrid = new ShiroBot.TgOfficialAdapter.TgOfficialAdapterConfig { Transport = " Hybrid ", ApiId = 1, ApiHash = "h", BotToken = "1:x" };
        Check(hybrid.UsesHybrid && !hybrid.UsesMtproto && hybrid.ToMtproto() is { ApiId: 1, ApiHash: "h", BotToken: "1:x" }, "hybrid transport selected");
        var transportDir = Directory.CreateTempSubdirectory("shirobot-hybrid-");
        try
        {
            try { MtprotoFileTransport.Create(new MtprotoAdapterConfig { BotToken = "1:x" }, transportDir.FullName, _ => { }); Check(false, "hybrid requires API ID"); }
            catch (InvalidOperationException e) { Check(e.Message.Contains("API ID"), "hybrid requires API ID"); }
            await using var transport = MtprotoFileTransport.Create(hybrid.ToMtproto(), transportDir.FullName, _ => { });
            var url = transport.DownloadUrlFor(FileId(5, 4, fileReference, 9, 10), "a b.zip", 30_000_000, null);
            Check(url is not null && url.StartsWith("http://127.0.0.1:") && url.EndsWith("/a%20b.zip"), "oversize download gets local URL");
            Check(transport.DownloadUrlFor(FileId(2, 1, null, 1, 2), null, 0, null) is null, "photo download stays on Bot API");
        }
        finally
        {
            transportDir.Delete(true);
        }

        if (failures > 0) throw new Exception($"MTProto: {failures}/{total} checks failed.");
        Console.WriteLine($"MTProto: {total}/{total} checks passed.");
    }
}
