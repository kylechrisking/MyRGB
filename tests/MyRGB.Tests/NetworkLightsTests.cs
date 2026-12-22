using MyRGB.Core;
using MyRGB.Providers.Network;

namespace MyRGB.Tests;

public class NetworkLightsTests
{
    [Fact]
    public void Reads_wled_info()
    {
        var info = WledInfo.Parse("""
            {"ver":"0.15.0","leds":{"count":60,"lc":1,"rgbw":false},"name":"Desk strip","mac":"A1B2C3D4E5F6"}
            """);
        Assert.NotNull(info);
        Assert.Equal("Desk strip", info.Name);
        Assert.Equal(60, info.LedCount);
        Assert.Equal("A1B2C3D4E5F6", info.Mac);
        Assert.Equal(0, info.MatrixWidth);
    }

    [Fact]
    public void Reads_a_matrix_only_when_it_covers_every_led()
    {
        Assert.Equal(16, WledInfo.Parse("""{"leds":{"count":256,"matrix":{"w":16,"h":16}}}""")!.MatrixWidth);
        Assert.Equal(0, WledInfo.Parse("""{"leds":{"count":250,"matrix":{"w":16,"h":16}}}""")!.MatrixWidth);
    }

    [Theory]
    [InlineData("""{"name":"router"}""")]
    [InlineData("""{"leds":{"count":0}}""")]
    [InlineData("<html>not json</html>")]
    public void Anything_else_is_not_wled(string json) => Assert.Null(WledInfo.Parse(json));

    [Fact]
    public void Splits_a_long_strip_into_dnrgb_packets()
    {
        var colors = Enumerable.Range(0, 600).Select(i => new Rgb((byte)i, (byte)(i >> 8), 7)).ToArray();
        Assert.Equal(2, WledPackets.PacketCount(colors.Length));
        var buf = new byte[WledPackets.BufferSize];

        int len = WledPackets.Write(buf, colors, 0);
        Assert.Equal(4 + 489 * 3, len);
        Assert.Equal(new byte[] { 4, WledPackets.TimeoutSeconds, 0, 0, 0, 0, 7 }, buf[..7]);

        len = WledPackets.Write(buf, colors, 1);
        Assert.Equal(4 + (600 - 489) * 3, len);
        Assert.Equal((byte)(489 >> 8), buf[2]);
        Assert.Equal((byte)(489 & 0xFF), buf[3]);
        Assert.Equal(new byte[] { 489 & 0xFF, 489 >> 8, 7 }, buf[4..7]);
    }

    [Fact]
    public void Lays_a_strip_out_left_to_right_and_a_matrix_as_its_grid()
    {
        var strip = WledDevice.Layout(new WledInfo("s", "", "", 3, 0, 0, false));
        Assert.Equal(new[] { 0f, 0.5f, 1f }, strip.Select(l => l.X));
        Assert.All(strip, l => Assert.Equal(0.5f, l.Y));

        var grid = WledDevice.Layout(new WledInfo("m", "", "", 6, 3, 2, false));
        Assert.Equal((1f, 0f), (grid[2].X, grid[2].Y));
        Assert.Equal((0f, 1f), (grid[3].X, grid[3].Y));
    }

    [Fact]
    public void Mdns_query_asks_for_wled_and_spots_answers()
    {
        var q = LightFinder.MdnsQuery("_wled._tcp.local");
        Assert.Equal(1, q[5]); // one question
        Assert.Null(LightFinder.Announces(q)); // a question, not an answer

        var answer = (byte[])q.Clone();
        answer[2] = 0x84; // response, authoritative
        Assert.Equal(NetworkLightKind.Wled, LightFinder.Announces(answer));
        var leaf = LightFinder.MdnsQuery("_nanoleafapi._tcp.local");
        leaf[2] = 0x84;
        Assert.Equal(NetworkLightKind.Nanoleaf, LightFinder.Announces(leaf));
    }
}

public class GoveeLanTests
{
    [Fact]
    public void Writes_govee_commands()
    {
        Assert.Equal("""{"msg":{"cmd":"colorwc","data":{"color":{"r":255,"g":16,"b":0},"colorTemInKelvin":0}}}""",
            System.Text.Encoding.UTF8.GetString(GoveeLan.Color(new Rgb(255, 16, 0))));
        Assert.Equal("""{"msg":{"cmd":"turn","data":{"value":0}}}""", System.Text.Encoding.UTF8.GetString(GoveeLan.Turn(false)));
        Assert.Equal("""{"msg":{"cmd":"scan","data":{"account_topic":"reserve"}}}""", System.Text.Encoding.UTF8.GetString(GoveeLan.Scan()));
    }

    [Fact]
    public void Reads_a_scan_answer()
    {
        var msg = GoveeLan.Parse("""{"msg":{"cmd":"scan","data":{"ip":"192.168.1.23","device":"1F:80:C5:32:32:36:72:4E","sku":"H6199","bleVersionHard":"3.01.01","bleVersionSoft":"1.03.01","wifiVersionHard":"1.00.10","wifiVersionSoft":"1.02.03"}}}"""u8);
        Assert.Equal("scan", msg?.Cmd);
        var info = GoveeLan.ReadScan(msg?.Data);
        Assert.Equal("192.168.1.23", info?.Address.ToString());
        Assert.Equal("H6199", info?.Model);
        Assert.Null(GoveeLan.Parse("not json"u8));
        Assert.Null(GoveeLan.ReadScan(GoveeLan.Parse("""{"msg":{"cmd":"scan","data":{"ip":"nope"}}}"""u8)?.Data));
    }
}

public class NanoleafTests
{
    private const string Info = """
        {"name":"Living room","serialNo":"S19124C8036","model":"NL42",
         "panelLayout":{"layout":{"numPanels":4,"sideLength":100,"positionData":[
           {"panelId":11,"x":0,"y":0,"o":0,"shapeType":7},
           {"panelId":22,"x":200,"y":0,"o":0,"shapeType":7},
           {"panelId":33,"x":100,"y":100,"o":0,"shapeType":7},
           {"panelId":0,"x":100,"y":0,"o":0,"shapeType":12}]}}}
        """;

    [Fact]
    public void Reads_panels_at_their_places_without_the_controller()
    {
        var info = NanoleafApi.ParseInfo(Info)!;
        Assert.Equal("Living room", info.Name);
        Assert.Equal(new[] { 11, 22, 33 }, info.Panels.Select(p => p.Id));
        // Wider than tall: x spans 0..1, y is centred, and the panel higher on the wall is nearer the top.
        Assert.Equal((0f, 0.75f), (info.Panels[0].X, info.Panels[0].Y));
        Assert.Equal((1f, 0.75f), (info.Panels[1].X, info.Panels[1].Y));
        Assert.Equal((0.5f, 0.25f), (info.Panels[2].X, info.Panels[2].Y));
    }

    [Fact]
    public void Writes_a_v2_stream_frame()
    {
        var panels = NanoleafApi.ParseInfo(Info)!.Panels;
        var buf = new byte[NanoleafApi.FrameSize(panels.Count)];
        int len = NanoleafApi.WriteFrame(buf, panels, new Rgb[] { new(1, 2, 3), new(4, 5, 6), new(7, 8, 9) });
        Assert.Equal(2 + 3 * 8, len);
        Assert.Equal(new byte[] { 0, 3, 0, 11, 1, 2, 3, 0, 0, 1, 0, 22, 4, 5, 6, 0, 0, 1 }, buf[..18]);
    }
}

public class HueTests
{
    [Fact]
    public void Reads_the_bridge_and_a_pairing_answer()
    {
        var b = HueApi.ParseBridge("""{"name":"Hue Bridge","bridgeid":"001788FFFE23BFC2","modelid":"BSB002","apiversion":"1.65.0"}""");
        Assert.Equal("001788FFFE23BFC2", b?.BridgeId);
        Assert.Null(HueApi.ParseBridge("""{"name":"router"}"""));
        Assert.Equal("abc123", HueApi.ParsePairing("""[{"success":{"username":"abc123"}}]"""));
        Assert.Null(HueApi.ParsePairing("""[{"error":{"type":101,"address":"","description":"link button not pressed"}}]"""));
    }

    [Fact]
    public void Lists_lights_that_dim_and_skips_plugs()
    {
        var lights = HueApi.ParseLights("""
            {"2":{"type":"Dimmable light","name":"Hall","uniqueid":"00:17:88:01:00:aa:bb:cc-0b","state":{"on":false,"bri":120}},
             "1":{"type":"Extended color light","name":"Desk","uniqueid":"00:17:88:01:00:11:22:33-0b","state":{"on":true,"bri":254,"xy":[0.3,0.3],"colormode":"xy"}},
             "3":{"type":"On/Off plug-in unit","name":"Plug","state":{"on":true}}}
            """)!;
        Assert.Equal(new[] { "Desk", "Hall" }, lights.Select(l => l.Name));
        Assert.True(lights[0].HasColor);
        Assert.False(lights[1].HasColor);
        Assert.Null(HueApi.ParseLights("""[{"error":{"type":1,"description":"unauthorized user"}}]"""));
    }

    [Fact]
    public void Turns_colors_into_hue_states()
    {
        Assert.Equal("""{"on":false,"transitiontime":1}""", HueApi.StateFor(Rgb.Black, true, true).ToJsonString());
        var red = HueApi.StateFor(new Rgb(255, 0, 0), true, false);
        Assert.True(red["on"]!.GetValue<bool>());
        Assert.Equal(254, red["bri"]!.GetValue<int>());
        Assert.Equal(0.7006, red["xy"]![0]!.GetValue<double>(), 3);
        Assert.Equal(0.2993, red["xy"]![1]!.GetValue<double>(), 3);
        var dim = HueApi.StateFor(new Rgb(0, 0, 128), false, true);
        Assert.Null(dim["on"]); // already on: leave it out
        Assert.Null(dim["xy"]); // no color in this bulb
        Assert.Equal(127, dim["bri"]!.GetValue<int>());
    }

    [Fact]
    public void Puts_a_light_back_as_it_was()
    {
        var before = System.Text.Json.Nodes.JsonNode.Parse("""{"on":true,"bri":80,"ct":366,"xy":[0.4,0.4],"colormode":"ct","reachable":true}""")!.AsObject();
        Assert.Equal("""{"on":true,"bri":80,"ct":366,"transitiontime":4}""", HueApi.RestoreFrom(before).ToJsonString());
    }
}
