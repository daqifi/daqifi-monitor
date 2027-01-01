using System.Globalization;
using Opc.Ua;
using Opc.Ua.Server;
using StatusCodes = Opc.Ua.StatusCodes;

namespace Daqifi.Monitor.Web;

/// <summary>
/// The boards as OPC UA shows them: one object for each board, with its state and its inputs. Nothing can be written, and
/// there is nothing to call. The address of a node stays the same when its board gets another name.
/// </summary>
internal sealed class OpcNodes(IServerInternal server, ApplicationConfiguration configuration, Fleet fleet)
    : AsyncCustomNodeManager(server, configuration, Namespace)
{
    public const string Namespace = "https://github.com/daqifi/daqifi-monitor";

    private const int AllAnalog = 16;
    private const int AllDigital = 16;
    private const string UnitNamespace = "http://www.opcfoundation.org/UA/units/un/cefact";

    private readonly Dictionary<int, BoardNode> _boards = [];
    private readonly SemaphoreSlim _update = new(1, 1);
    private FolderState _root = null!;

    public override async ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken cancellationToken = default)
    {
        await base.CreateAddressSpaceAsync(externalReferences, cancellationToken);
        _root = new FolderState(null)
        {
            NodeId = new NodeId("boards", NamespaceIndex),
            BrowseName = new QualifiedName("DAQiFi", NamespaceIndex),
            DisplayName = new LocalizedText("DAQiFi"),
            TypeDefinitionId = ObjectTypeIds.FolderType,
            ReferenceTypeId = ReferenceTypeIds.Organizes,
        };
        _root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        AddExternalReference(ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, false, _root.NodeId, externalReferences);
        await AddPredefinedNodeAsync(SystemContext, _root, PredefinedNodeRegistration.TopLevel, cancellationToken);
        await UpdateAsync(cancellationToken);
    }

    /// <summary>Takes over what the monitor knows now. It never asks a board.</summary>
    public async Task UpdateAsync(CancellationToken ct)
    {
        await _update.WaitAsync(ct);
        try
        {
            var stations = fleet.Stations;
            foreach (var gone in _boards.Keys.Except(stations.Select(s => s.Id)).ToList())
            {
                await DeleteNodeAsync(SystemContext, _boards[gone].Root.NodeId, ct);
                _boards.Remove(gone);
            }

            foreach (var station in stations)
            {
                if (!_boards.TryGetValue(station.Id, out var board))
                {
                    board = new BoardNode(_root, station.Id, NamespaceIndex);
                    board.Show(station, SystemContext);
                    await AddNodeAsync(SystemContext, _root.NodeId, board.Root, ct);
                    _boards[station.Id] = board;
                }

                board.Show(station, SystemContext);
            }
        }
        finally
        {
            _update.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _update.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class BoardNode
    {
        private readonly Dictionary<string, BaseDataVariableState> _values = [];
        private readonly string _id;
        private readonly ushort _space;

        public BoardNode(FolderState parent, int id, ushort space)
        {
            _id = id.ToString(CultureInfo.InvariantCulture);
            _space = space;
            Root = new BaseObjectState(parent)
            {
                NodeId = new NodeId(_id, space),
                BrowseName = new QualifiedName("Board" + _id, space),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
            };

            Add("Online", "The monitor reached the board at its last look, which is at most a minute ago.", DataTypeIds.Boolean);
            Add("LastContact", "When the monitor last reached the board.", DataTypeIds.UtcTime);
            Add("Battery", "The charge of the battery.", DataTypeIds.Double, ("%", "percent", 20529));
            Add("RecordingWanted", "The owner has started a recording and not stopped it.", DataTypeIds.Boolean);
            Add("Recording", "That recording runs.", DataTypeIds.Boolean);
            Add("Samples", "The samples in the file that is recorded now.", DataTypeIds.Int64);
            Add("LostSamples", "The samples that the board lost in the file that it writes to its card now.", DataTypeIds.Int64);
            Add("CardTrouble", "The SD card failed and has not proved yet that it works again.", DataTypeIds.Boolean);
            Add("CardFree", "The free bytes of the SD card, after the last collection.", DataTypeIds.Int64);
            Add("LastCollection", "When a file last came from the board.", DataTypeIds.UtcTime);
            Add("NextCollection", "When the monitor collects the file that is recorded now.", DataTypeIds.UtcTime);
            Add("Trouble", "What the owner was told and is not over. Empty if there is nothing.", DataTypeIds.String);
            for (var i = 0; i < AllAnalog; i++)
            {
                Add(Analog(i), "The last voltage of this input, while the samples come straight to the computer.", DataTypeIds.Double, ("V", "volt", 5655636));
            }

            for (var i = 0; i < AllDigital; i++)
            {
                Add(Digital(i), "The last state of this input, while the samples come straight to the computer.", DataTypeIds.Boolean);
            }
        }

        public BaseObjectState Root { get; }

        public void Show(Station station, ServerSystemContext context)
        {
            var view = station.Engine.View();
            var news = BoardNews.Of(station, view);
            if (Root.DisplayName.Text != news.Name)
            {
                Root.DisplayName = new LocalizedText(news.Name);
            }

            // A board out of reach can still record. What nobody knows has no value, and its status says why.
            var why = news.Online ? StatusCodes.BadOutOfService : StatusCodes.BadNoCommunication;
            Set("Online", news.Online, why);
            Set("LastContact", TimeOf(news.LastContact), why);
            Set("Battery", news.Battery is { } battery ? (double)battery : default(Variant), why);
            Set("RecordingWanted", news.Wanted, why);
            Set("Recording", news.Recording is { } recording ? recording : default(Variant), why);
            Set("Samples", news.Samples is { } samples ? samples : default(Variant), why);
            Set("LostSamples", news.LostSamples is { } lost ? lost : default(Variant), why);
            Set("CardTrouble", news.CardTrouble, why);
            Set("CardFree", news.CardFree is { } free ? free : default(Variant), why);
            Set("LastCollection", TimeOf(news.LastCollection), why);
            Set("NextCollection", TimeOf(news.NextCollection), why);
            Set("Trouble", news.Trouble ?? "", why);
            for (var i = 0; i < AllAnalog; i++)
            {
                Set(Analog(i), view.Values?.Volts.TryGetValue(i, out var volts) == true && double.IsFinite(volts) ? volts : default(Variant), why);
            }

            for (var i = 0; i < AllDigital; i++)
            {
                Set(Digital(i), view.Values?.Digital is { } digital && i < digital.Count ? digital[i] : default(Variant), why);
            }

            Root.ClearChangeMasks(context, includeChildren: true);
        }

        private static string Analog(int input) => string.Create(CultureInfo.InvariantCulture, $"AI{input}");

        private static string Digital(int input) => string.Create(CultureInfo.InvariantCulture, $"DIO{input}");

        private static Variant TimeOf(DateTimeOffset? at) => at is { } time ? new Variant(new DateTimeUtc(time.UtcDateTime)) : default;

        private void Add(string name, string description, NodeId type, (string Short, string Long, int Id)? unit = null)
        {
            BaseDataVariableState value;
            if (unit is { } u)
            {
                var analog = new AnalogUnitState(null);
                analog.EngineeringUnits = PropertyState<EUInformation>.With<StructureBuilder<EUInformation>>(
                    analog, new EUInformation(u.Short, u.Long, UnitNamespace) { UnitId = u.Id });
                Describe(analog.EngineeringUnits, _id + "." + name + ".EngineeringUnits", new QualifiedName(BrowseNames.EngineeringUnits), DataTypeIds.EUInformation);
                analog.EngineeringUnits.TypeDefinitionId = VariableTypeIds.PropertyType;
                analog.EngineeringUnits.ReferenceTypeId = ReferenceTypeIds.HasProperty;
                value = analog;
            }
            else
            {
                value = new BaseDataVariableState(null);
            }

            Describe(value, _id + "." + name, new QualifiedName(name, _space), type);
            value.Description = new LocalizedText(description);
            value.TypeDefinitionId = unit is null ? VariableTypeIds.BaseDataVariableType : VariableTypeIds.AnalogUnitType;
            value.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            Root.AddChild(value);
            _values[name] = value;
        }

        private void Describe(BaseVariableState node, string id, QualifiedName name, NodeId type)
        {
            node.NodeId = new NodeId(id, _space);
            node.BrowseName = name;
            node.DisplayName = new LocalizedText(name.Name);
            node.DataType = type;
            node.ValueRank = ValueRanks.Scalar;
            node.AccessLevel = node.UserAccessLevel = AccessLevels.CurrentRead;
        }

        private void Set(string name, Variant value, StatusCode why)
        {
            var node = _values[name];
            var status = value.IsNull ? why : StatusCodes.Good;
            if (node.Value != value)
            {
                node.Value = value;
            }

            if (node.StatusCode != status)
            {
                node.StatusCode = status;
            }

            node.Timestamp = DateTimeUtc.Now;
        }
    }
}
