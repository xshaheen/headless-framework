// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Caching;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.Encryption;
using Headless.Features;
using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Idempotency;
using Headless.Messaging;
using Headless.Permissions;
using Headless.Search;
using Headless.Sequences;
using Headless.Settings;
using Headless.Sql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins the checksum of every step every relational feature contributes, built with default names, to the text that
/// step shipped with. A database records a step's checksum once and fails every later start whose step text differs,
/// so a released step is never edited: restore its text and add a new step that changes the objects instead.
/// </summary>
public sealed class ReleasedSchemaStepChecksumTests : TestBase
{
    [Fact]
    public void should_keep_every_step_at_the_text_it_shipped()
    {
        var actual = _Steps().ToDictionary(static s => s.Key, static s => s.Checksum, StringComparer.Ordinal);

        var changed = actual
            .Where(s =>
                _Pinned.TryGetValue(s.Key, out var pinned) && !string.Equals(pinned, s.Value, StringComparison.Ordinal)
            )
            .Select(static s => s.Key)
            .ToList();
        var unpinned = actual.Keys.Where(static key => !_Pinned.ContainsKey(key)).ToList();
        var removed = _Pinned.Keys.Where(key => !actual.ContainsKey(key)).ToList();

        changed
            .Should()
            .BeEmpty(
                "a released step is never edited: restore its text and add a new step (a step no release shipped may "
                    + "change, with its pin)"
            );
        removed.Should().BeEmpty("a released step is never removed or renumbered");
        unpinned
            .Should()
            .BeEmpty(
                "every step is pinned, so an edit after it ships fails here; add these lines to the pins:\n"
                    + string.Join('\n', unpinned.Select(key => $"        [\"{key}\"] = \"{actual[key]}\","))
            );
    }

    [Fact]
    public void should_accept_the_texts_releases_shipped_by_mistake()
    {
        var actual = _Steps()
            .Where(static s => s.Superseded.Count > 0)
            .ToDictionary(static s => s.Key, static s => string.Join(',', s.Superseded), StringComparer.Ordinal);

        actual
            .Should()
            .Equal(
                _PinnedSuperseded,
                "a superseded checksum is the text a release shipped, so it never changes; the current lines are:\n"
                    + string.Join('\n', actual.Select(static s => $"        [\"{s.Key}\"] = \"{s.Value}\","))
            );
    }

    private static IEnumerable<(string Key, string Checksum, IReadOnlyList<string> Superseded)> _Steps()
    {
        foreach (var (provider, contributions) in _Contributions())
        {
            foreach (var contribution in contributions)
            {
                foreach (var step in contribution.Steps)
                {
                    yield return (
                        $"{provider}/{contribution.Feature}/{step.Version}",
                        SchemaRunnerChecksum.ForStep(step),
                        step.SupersededChecksums
                    );
                }
            }
        }
    }

    private static IEnumerable<(string Provider, IReadOnlyList<SchemaContribution> Contributions)> _Contributions()
    {
        yield return ("PostgreSql", _Resolve(_AddPostgreSql));
        yield return ("SqlServer", _Resolve(_AddSqlServer));
        yield return ("Sqlite", _Resolve(_AddSqlite));
    }

    private static IReadOnlyList<SchemaContribution> _Resolve(Action<IServiceCollection> add)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessCaching(setup => setup.UseInMemory());
        services.AddUnitOfWork();
        add(services);

        using var provider = services.BuildServiceProvider();
        var contributions = provider.GetServices<SchemaContribution>().ToList();
        contributions.Should().NotBeEmpty();

        return contributions;
    }

    private static void _AddPostgreSql(IServiceCollection services)
    {
        services.AddPostgreSqlSql("Host=localhost;Database=pins");
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSql());
        services.AddHeadlessCoordination(setup => setup.UsePostgreSql());
        services.AddHeadlessDistributedLocks(setup => setup.UsePostgreSql());
        services.AddHeadlessEncryption(setup => setup.UseLocalKey(static _ => { }).UsePostgreSql());
        services.AddHeadlessFeatures(setup => setup.UsePostgreSql());
        services.AddHeadlessFencing(setup => setup.UsePostgreSql());
        services.AddHeadlessIdempotency(setup => setup.UsePostgreSql());
        services.AddHeadlessPermissions(setup => setup.UsePostgreSql());
        services.AddHeadlessSearch(setup => setup.UsePostgreSql().AddArabicSearch().AddLocalizedTextSearch());
        services.AddHeadlessSequences(setup => setup.UsePostgreSql());
        services.AddHeadlessSettings(setup => setup.UsePostgreSql());
        services.AddHeadlessMessaging(setup =>
        {
            setup.UsePostgreSql();
            setup.AddOutbox("pins").UsePostgreSql("Host=localhost;Database=pins_outbox");
        });
    }

    private static void _AddSqlServer(IServiceCollection services)
    {
        services.AddSqlServerSql("Server=localhost;Database=pins");
        services.AddHeadlessAuditLog(setup => setup.UseSqlServer());
        services.AddHeadlessCoordination(setup => setup.UseSqlServer());
        services.AddHeadlessDistributedLocks(setup => setup.UseSqlServer());
        services.AddHeadlessEncryption(setup => setup.UseLocalKey(static _ => { }).UseSqlServer());
        services.AddHeadlessFeatures(setup => setup.UseSqlServer());
        services.AddHeadlessFencing(setup => setup.UseSqlServer());
        services.AddHeadlessIdempotency(setup => setup.UseSqlServer());
        services.AddHeadlessPermissions(setup => setup.UseSqlServer());
        services.AddHeadlessSequences(setup => setup.UseSqlServer());
        services.AddHeadlessSettings(setup => setup.UseSqlServer());
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseSqlServer();
            setup.AddOutbox("pins").UseSqlServer("Server=localhost;Database=pins_outbox");
        });
    }

    private static void _AddSqlite(IServiceCollection services)
    {
        services.AddSqliteSql("Data Source=pins.db");
        services.AddHeadlessCoordination(setup => setup.UseSqlite());
        services.AddHeadlessFeatures(setup => setup.UseSqlite());
        services.AddHeadlessFencing(setup => setup.UseSqlite());
        services.AddHeadlessIdempotency(setup => setup.UseSqlite());
        services.AddHeadlessPermissions(setup => setup.UseSqlite());
        services.AddHeadlessSequences(setup => setup.UseSqlite());
        services.AddHeadlessSettings(setup => setup.UseSqlite());
    }

    private static readonly Dictionary<string, string> _Pinned = new(StringComparer.Ordinal)
    {
        ["PostgreSql/AuditLog/1"] = "D88F8D43582AE36ED380F7CD23915DE4BE112BF22AE5DD8ADE71CACB5F7D411A",
        ["PostgreSql/AuditLog/2"] = "FADD9352CEB3D3679D8F70FF1A713F8654A150F1C87202F15CFB13902F4A710F",
        ["PostgreSql/AuditLog/6"] = "A73E74257BEBAA410482E570EEF91142DA829B28164E5F51048C9C9159963B09",
        ["PostgreSql/Coordination/1"] = "4177B18E6107F35CACACE56B5B524045877C1AE88954A3088E8D8B25F493BBDA",
        ["PostgreSql/Coordination/2"] = "570846152B29F2A9CAD1326BB07F3E29D684DF93F044F40474C39DA700EBC559",
        ["PostgreSql/DistributedLocks/1"] = "948CE5F6882C7505156B971FEFB00C7E385DC5C17DCE2E9826B63BB5FF3B8D4C",
        ["PostgreSql/Encryption/1"] = "7681081F117FB4004C73CC5471DAACC6BB26D18CE9BA5827E886766076FB9EBC",
        ["PostgreSql/Features/1"] = "7400C521BD46ED55CBD314B725AB43F3A45E6A11CFAB32A5F59976FB71D28ABE",
        ["PostgreSql/Features/2"] = "EE3302C0E8A4B9279C8B15B208E7B5F3DF197A0AD6833010A13E9D398DD83F8B",
        ["PostgreSql/Features/3"] = "185788060C474793D7FB377BA759E572969925A0B187AA43111076ECA9A9FA40",
        ["PostgreSql/Fencing/1"] = "692354083A3066D8AEACC90C6711DF59AAD826577125F32B18F77D1008E511D0",
        ["PostgreSql/Idempotency/1"] = "798601C9996096664110F2720E9FBD526F81B4257649128179A8AFA766C9B0DA",
        ["PostgreSql/Idempotency/2"] = "2EA110D0CE71D0F5883E55ED4DC3B788A5394E904F163244345BD887F208B55F",
        ["PostgreSql/Permissions/1"] = "154676B08D06A5E787718E78266C550229480D59611C1D40382221DCA5B88C02",
        ["PostgreSql/Permissions/2"] = "ACC218B58C36110849338AB624538CF4D3502472FA6490A062A2B01EE723515C",
        ["PostgreSql/Permissions/3"] = "403E4B72087E7B6EFE9ECD7CD7EC5325808CF056F34B111B84A10FE5E160CC03",
        ["PostgreSql/Permissions/4"] = "45C140196094F61F24DFF7996A8FE9635D67C076AE283A5814EBB76AC21BACFA",
        ["PostgreSql/Permissions/5"] = "D2E64DDB2F6B608156CBBD0F6A4F042D4733827A5EABD55BF96F8081CAFC2C64",
        ["PostgreSql/ArabicSearch/1"] = "D43E7E309B53333A7B4FF4E5DEF859FA6C653CE219A5D012DA5694423BD97F69",
        ["PostgreSql/ArabicSearch/2"] = "46A2FB27E5ED014D7580CE89737E965C22BB1CAD4C7EF5B77FC9489CB3A6A51F",
        ["PostgreSql/LocalizedTextSearch/1"] = "6E6A2FB4E1583E7270EDBB2A474CBB3857B44EE8E6CD19AAE7171915F4CFC0B9",
        ["PostgreSql/LocalizedTextSearch/2"] = "AB260A9DDF441EDC084AB3EE4E017355D60FBC5254263EF2FF632DA2097E4546",
        ["PostgreSql/Sequences/1"] = "4BD48BC0A5A6C922C71E0C7D512CA9524A654F65610805407413BA2E3B0711EF",
        ["PostgreSql/Settings/1"] = "371FDF56AEA19FA57736D4964D2C1D00CFFB4CFF341F5A536C1C19EC71BB7BCA",
        ["PostgreSql/Settings/2"] = "9B0220E265BC09255C2B2B1BFE0113E186E44C3FAA98F69C46B2DB0262E84507",
        ["PostgreSql/Settings/3"] = "7EBDCEDBF0912CA0FA67C812EDFA41570273B3C6B7AB21A49DA2B85FDC4DF723",
        ["PostgreSql/Settings/4"] = "82F27339BEADFFFC298C82428A3923458EA4BD75D1A5FC4E9AFCCA1B8155CF2E",
        ["PostgreSql/MessagingOutbox/1"] = "96F82997E9B4EE7D91FD7C8489CEA88373CD5D21DBC6117DD40616C4015C70D8",
        ["PostgreSql/MessagingOutbox/2"] = "E9EEA8B444742252EA9530C73340D652BDBEF0D1301D17B2B1CBA4C19B9EE14F",
        ["PostgreSql/MessagingOutbox/3"] = "2D050600B7D90789A846946CA286389A00CE2731E8079C436E9D3FD331674499",
        ["PostgreSql/MessagingOutbox/4"] = "C9CC0B34907AB5C39AF61DE322F595BA483F72A0CAEC9B6871B0D9A2ABD3D247",
        ["PostgreSql/MessagingOutbox/5"] = "DC0C44A8C81CD0445808FCCE9855CCB793C8D122DBD5E6FC22F90E0C826D14EC",
        ["PostgreSql/MessagingOutbox/6"] = "D9B0211D166AA8B3A2A2FEFAF85519C848C6BD8222507BEC3044622B16F6D6D8",
        ["PostgreSql/Messaging/1"] = "E6FD3BBC3E62F532CF789CA65929FA1EFD7BC8B5DD570142C91876FB9063EE9E",
        ["PostgreSql/Messaging/2"] = "A288549E80AADDED85D3FDA5F1E98D6F4E16FFD417409848C91A7582E9E11061",
        ["PostgreSql/Messaging/3"] = "3395C3E30004006D06B2DE17352D03F54E5C11B4799D9411876C494D98E34E48",
        ["PostgreSql/Messaging/4"] = "5D99D7804DB4122570176CF0ADE307C667A15A87B3000FCD966CB0F13DDAD556",
        ["PostgreSql/Messaging/5"] = "8106EE8F3FDCFCF3B03238DA213F977E67EF40849D02A8D98E00A32F9B036346",
        ["PostgreSql/Messaging/6"] = "AD420C20472E55AA0F1806357D9A865E4B74B0B3694DD7DE198FBD403025C04D",
        ["PostgreSql/Messaging/7"] = "540D97C605BCC5E69CBF13D8E855470CECC2204C4E2DBAC89C0DB9848CCFD5FE",
        ["PostgreSql/Messaging/8"] = "9AFE31E555DAF66520DA1EAE0570B079E61E184E808A76373DA871CA065D1A48",
        ["PostgreSql/Messaging/9"] = "3AB76012362C951457C75695CF5BF93C77A03C81BD5E1D377465539B7EF6539E",
        ["SqlServer/AuditLog/1"] = "4F7A145FF922D672E599B0D55F683A39A4DAEF2579A0D97CE21F281711763764",
        ["SqlServer/AuditLog/2"] = "3CE23C640885E8278234F444855C93F97B8AB3C5F327E6DE0FF70300FE7A546E",
        ["SqlServer/AuditLog/4"] = "3CC545C8BA8ADA0CEFA8B2B9249D31CF7EB40BAC8D03F02BB08CD92703A2A344",
        ["SqlServer/Coordination/1"] = "C9B558A73A0A826284AEE637DA43CC5CC4468130712E331A6314326E0B719912",
        ["SqlServer/Coordination/2"] = "6D3B8A6E5FBF362370919C563D24A9A5F931EE37FCB73A563BEDD99C6796F592",
        ["SqlServer/DistributedLocks/1"] = "E455F81C6E5D8D339970552DEE020E62A1CA617DA2D03919CD8E00E0C1C6EF29",
        ["SqlServer/Encryption/1"] = "7C50F59E112ACEAA8312C6BEC1539BABF96D4A328FC5CE820472A6E1F163BA44",
        ["SqlServer/Features/1"] = "778A05ACDE87523D581F2B46A3730E2B9144B2344F7A29BCEEA08208142C9FDD",
        ["SqlServer/Features/2"] = "FAFD1A8D6EA3E577117D1454F28665F2EAB94282B50D0C5EA8D7817A8B27BF4E",
        ["SqlServer/Features/3"] = "2F7C12C07E504B64D1BF94694A55FCFC79C5383650263F47D99F5B9E771D14C9",
        ["SqlServer/Features/4"] = "A373E9EAA0EEF83DD817A65EA74105D29A9742073424BD2CE6F0EB6247D0AE3D",
        ["SqlServer/Fencing/1"] = "0288CF1C23E9A4C764AAE00107B9539ABC7C84CEED25E0B4110936A02645E5E3",
        ["SqlServer/Idempotency/1"] = "6FAEF11B08AC43B24458CEF71A53B27EB82F9277BD41BF1ADE6E62AFEB1D7FCA",
        ["SqlServer/Idempotency/2"] = "878966A7303491C1E25AC712E532C19A4AB7D8E8C36DC1142DA9555416509485",
        ["SqlServer/Permissions/1"] = "7301A5F755D424954492102DB67A0D6A544F439541E8B45BC8BFB3877B97C2C9",
        ["SqlServer/Permissions/2"] = "7DDEC132AAEF3AE8B08D2642E9F5E727066CEFB1DF355AC38741A9ABE9C4F44E",
        ["SqlServer/Permissions/3"] = "2AA102811B0D5EE21D10C78E6E9302F0A2968768F8BAEE768257E404ACEBCFEF",
        ["SqlServer/Permissions/4"] = "1C2C29D54F7AF3ADC7E6FAB9DE8623F50516950EA117D76619E73E71801EF23F",
        ["SqlServer/Permissions/5"] = "A971D223CE78951ABBCC1031E224107C0E132C5ECD69B8BA0B5149FBF9773574",
        ["SqlServer/Permissions/6"] = "C49974221BE64FCFA82BC417EEC80291AF986FC9393128B628025B32446DA618",
        ["SqlServer/Permissions/7"] = "CF2D27E235A843214FC36A94541B0276E923F3674A7A26D3E59BF3C7C90E72EF",
        ["SqlServer/Sequences/1"] = "CD326BAAB4E4084BE7059BB93ED71BEDC4C38AFDBBF077332209828EE8092F28",
        ["SqlServer/Settings/1"] = "1E1A773F3622AAEB3D558E6B3BB669A08794956DA49A001F4C2BEE85A22DF5F2",
        ["SqlServer/Settings/2"] = "F93B9DBAFE0B8EB20D8E30EAC77B372553A3E06623BC8705D6E4E47055A2049C",
        ["SqlServer/Settings/3"] = "CB9EB8EE533A588229DC489EB54E1E3A8E68F7964F6C33DA200D3EF3C00E6288",
        ["SqlServer/Settings/4"] = "71DCCC8A50EBE845087EFE542DFA662798F9B22A3D8683977D42122B6E04D956",
        ["SqlServer/Settings/5"] = "544C471B740D31FDB70C1F433028BBBF2FC3B17D9E9668E829D16955AA12DF68",
        ["SqlServer/Settings/6"] = "419EE15415502F045B19656D36483BC4F002314E2046446A1156D8AA43B932B0",
        ["SqlServer/MessagingOutbox/1"] = "CB95DA08629B12D230B4C8716815FD7D7E32A4F51ED5799004B0D3F7656BF7E3",
        ["SqlServer/MessagingOutbox/2"] = "8ECBA048D00D676EC45403132927E239CF40B19D312933DF5780F6CB52882CED",
        ["SqlServer/MessagingOutbox/3"] = "BFAC7DDCFC8F47D50943227CC0215D7B59C3021948B6AEC62D8E0A45F5321846",
        ["SqlServer/MessagingOutbox/4"] = "CE34346FD629A9ADA72071BF472F600A9E5E5664EC7C1AE57E1D56CA9855BD8B",
        ["SqlServer/Messaging/1"] = "BCD3ADFA8CB025BA9343CEDC449CB94507644378E15815EB4272D61DC3B91626",
        ["SqlServer/Messaging/2"] = "AE0A034F7D90B19C128264E560B0C5DB346FD9E4A9A8E067694A884B3FAA6131",
        ["SqlServer/Messaging/3"] = "8895B2EB76C85C1FEF855AF52C9855C989827BCD5D1753AF9320A33114F80741",
        ["SqlServer/Messaging/4"] = "2B60440F6D6D35496EBA9CBF688A0E3ED7BF960D00415DC7154FFBB604FAADF5",
        ["SqlServer/Messaging/5"] = "3811B41AE7B4BE9721196CA4C1BACE61BEDC60AD9650DC70FCD3A8F1C12F0C5B",
        ["SqlServer/Messaging/6"] = "DB547318362DCC4492BF33B995D978D4F6AE1A1098D4503B859A5EDE637A3E8E",
        ["SqlServer/Messaging/7"] = "74FB050B56BE87E05DF55A4F606822C95474B8A4EDE5A1E9B721AC40F100E828",
        ["SqlServer/Messaging/8"] = "04CA605EAF20B03BDD9D54A54E21656CAA89C0489624B2234B62F28CF3410780",
        ["Sqlite/Coordination/1"] = "D8ADF9CC00E86D787048FDF1FDA1952DC0C19E2F2EAEEC23D091DC94BF7B5200",
        ["Sqlite/Coordination/2"] = "E8B187D22471CD55B1BD1FCA9367CF8D991A7D0488CEA9A36A51A99400A0A0E2",
        ["Sqlite/Features/1"] = "F71BF8A4617A7E0C1498137E6984D44A74DC9797AB6C32B4B52537EE0586B974",
        ["Sqlite/Fencing/1"] = "6599A1F3D3572BA64A4962703F941A146F41CF1204B130A22E12BF012ADE5A9B",
        ["Sqlite/Idempotency/1"] = "E52DBF24F8284701356192F1D1F43048FC5ECCCD99828517B8C6248F5510C662",
        ["Sqlite/Idempotency/2"] = "8286F2B2D3995C5A168EE305AAE9271911CACA5DC8A7F9EBF55C93DFD882A2BF",
        ["Sqlite/Permissions/1"] = "349F8AF3114F4207BED01C9194AFBB3A16EB3909936224F4CC6B5AD693BB2655",
        ["Sqlite/Sequences/1"] = "59F420574C7EC5BC92F7242143EE1D7FE949EA91CAE210DE72B5809133AEF115",
        ["Sqlite/Settings/1"] = "4D440C361B883D9085D0F7F8EEBD17A703F2ABA1FA743DBC8A7CB0A89C6CD711",
    };

    private static readonly Dictionary<string, string> _PinnedSuperseded = new(StringComparer.Ordinal)
    {
        ["PostgreSql/Permissions/2"] = "F69394F9B47E67F72B8642D38BB77832AB1890B5C4194C182D9A2F8B21D3E487",
        ["PostgreSql/Messaging/2"] = "B6981D4E2BCBCD06DE047B856262C7BBC9331F7A16DD6D57B97622C3E624FDD5",
        ["SqlServer/Permissions/1"] = "80F5BD0C6539425C5BC170EECC874F6C8A9DF6D20F70D785A755D906CCD05B53",
        ["SqlServer/Permissions/2"] = "5FAB82BDD0453780125BCF221F7E3E085ADD47B010DA7A06BDD7D3F521A0B50A",
        ["SqlServer/Messaging/1"] = "41E2931690A4129C1DD2016A042D02EF410500DB05F6C40463DFC6BA4979C7ED",
    };
}
