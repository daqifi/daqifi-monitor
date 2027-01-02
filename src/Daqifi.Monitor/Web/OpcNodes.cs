using Daqifi.Monitor.Recordings;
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

    /// <summary>A board has these from the start, also before the monitor reached it, so that a program finds them after a restart.</summary>
    private const int UsualInputs = 16;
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

                if (station.Engine.View().Board is { } known)
                {
                    foreach (var node in board.AddInputs(known.AnalogChannels, known.Configuration.DigitalPortCount).ToList())
                    {
                        await AddNodeAsync(SystemContext, board.Root.NodeId, node, ct);
                    }
                }

                await TakeSensorsAsync(board, station.Engine.View().SensorsInUse, ct);
                board.Show(station, SystemContext);
            }
        }
        finally
        {
            _update.Release();
        }
    }

    private async Task TakeSensorsAsync(BoardNode board, IReadOnlyList<Sensor> sensors, CancellationToken ct)
    {
        foreach (var gone in board.Sensors.Except(sensors.Select(s => s.Input)).ToList())
        {
            await DeleteNodeAsync(SystemContext, board.RemoveSensor(gone), ct);
        }

        foreach (var sensor in sensors)
        {
            if (!board.Sensors.Contains(sensor.Input))
            {
                await AddNodeAsync(SystemContext, board.Root.NodeId, board.AddSensor(sensor.Input), ct);
            }

            board.Describe(sensor);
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
            foreach (var node in AddInputs(UsualInputs, UsualInputs))
            {
                Root.AddChild(node);
            }
        }

        public BaseObjectState Root { get; }

        private int _analog;
        private int _digital;

        /// <summary>Makes the nodes that are missing for a board with so many inputs. Those that are there stay.</summary>
        public IEnumerable<BaseDataVariableState> AddInputs(int analog, int digital)
        {
            for (; _analog < analog; _analog++)
            {
                yield return Make(
                    Analog(_analog), "The last voltage of this input, while the samples come straight to the computer.", DataTypeIds.Double, ("V", "volt", 5655636));
            }

            for (; _digital < digital; _digital++)
            {
                yield return Make(
                    Digital(_digital), "The last state of this input, while the samples come straight to the computer.", DataTypeIds.Boolean, null);
            }
        }

        /// <summary>The inputs with a node for their sensor.</summary>
        public HashSet<int> Sensors { get; } = [];

        /// <summary>The name and the unit of a sensor can change. Its node and address stay, so that a program goes on with it.</summary>
        public void Describe(Sensor sensor)
        {
            var node = (AnalogUnitState)_values[SensorOn(sensor.Input)];
            if (node.DisplayName.Text != sensor.Name)
            {
                node.DisplayName = new LocalizedText(sensor.Name);
            }

            if (node.EngineeringUnits!.Value?.DisplayName.Text != sensor.Unit)
            {
                node.EngineeringUnits.Value = UnitOf(sensor.Unit);
            }
        }

        public BaseDataVariableState AddSensor(int input)
        {
            Sensors.Add(input);
            return Make(
                SensorOn(input), "The last value of the sensor on this input, while the samples come straight to the computer.", DataTypeIds.Double, ("", "", -1));
        }

        /// <summary>Returns the address of the node that has to go.</summary>
        public NodeId RemoveSensor(int input)
        {
            Sensors.Remove(input);
            _values.Remove(SensorOn(input), out var node);
            return node!.NodeId;
        }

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
            for (var i = 0; i < _analog; i++)
            {
                Set(Analog(i), view.Values?.Volts.TryGetValue(i, out var volts) == true && double.IsFinite(volts) ? volts : default(Variant), why);
            }

            foreach (var input in Sensors)
            {
                var value = view.Values?.Sensors.FirstOrDefault(s => s.Sensor.Input == input).Value;
                Set(SensorOn(input), value is { } number ? number : default(Variant), why);
            }

            for (var i = 0; i < _digital; i++)
            {
                Set(Digital(i), view.Values?.Digital is { } digital && i < digital.Count ? digital[i] : default(Variant), why);
            }

            Root.ClearChangeMasks(context, includeChildren: true);
        }

        private static string Analog(int input) => string.Create(CultureInfo.InvariantCulture, $"AI{input}");

        private static string SensorOn(int input) => Analog(input) + "Sensor";

        private static string Digital(int input) => string.Create(CultureInfo.InvariantCulture, $"DIO{input}");

        private static Variant TimeOf(DateTimeOffset? at) => at is { } time ? new Variant(new DateTimeUtc(time.UtcDateTime)) : default;

        /// <summary>The unit as the UNECE names it. Its number is made of the letters of its code. A unit without a code keeps its text.</summary>
        private static EUInformation UnitOf(string unit)
        {
            var code = unit switch
            {
                "°C" => "CEL", "°F" => "FAH", "K" => "KEL", "V" => "VLT", "A" => "AMP", "mA" => "4K", "bar" => "BAR", "psi" => "PS",
                "Pa" => "PAL", "kPa" => "KPA", "%" => "P1", "kg" => "KGM", "g" => "GRM", "N" => "NEW", "mm" => "MMT", "cm" => "CMT",
                "m" => "MTR", "m/s" => "MTS", "Hz" => "HTZ", _ => null,
            };
            return new EUInformation(unit, unit, code is null ? Namespace : UnitNamespace) { UnitId = code?.Aggregate(0, (id, letter) => (id << 8) | letter) ?? -1 };
        }

        private void Add(string name, string description, NodeId type, (string Short, string Long, int Id)? unit = null) =>
            Root.AddChild(Make(name, description, type, unit));

        private BaseDataVariableState Make(string name, string description, NodeId type, (string Short, string Long, int Id)? unit)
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
            _values[name] = value;
            return value;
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
