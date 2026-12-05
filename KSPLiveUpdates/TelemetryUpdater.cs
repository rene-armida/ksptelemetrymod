using IniParser;
using IniParser.Model;
using KerbalEngineer.Flight;
using KerbalEngineer.Flight.Readouts.Body;
// see https://github.com/jrbudda/KerbalEngineer/tree/master/KerbalEngineer/Flight/Readouts/Vessel
using KerbalEngineer.Flight.Readouts.Vessel;
using KerbalEngineer.Helpers;
using KSP;
using KSP.UI.Screens.Flight;
using Steamworks;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Linq.Expressions;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using VehiclePhysics;
using static System.Collections.Specialized.BitVector32;
using static UnityEngine.TouchScreenKeyboard;

namespace KSPLiveTelemetry
{
    // raised to indicate that the game communicated via shared mem that we are shutting down
    internal class ShutdownRequest : Exception
    { }

    // raised to indicate we successfully read from shared memory but got a flag left by the initializiation procedure; 
    // i.e. nothing has been written by the game yet
    internal class AwaitingData : Exception
    { }

    internal class EngineSummary
    {
        // user-readable name
        public string Name;
        // a short string identifier used by the game
        public string ID;
        public double Thrust;
        public double Isp;
        public int Qty;
        public int QtyActive;
        public int StartStage;


        // TODO: restore startStage? is that useful?
        public EngineSummary(string id, string name, double thrust, double isp)
        {
            Name = name;
            ID = id;
            Thrust = thrust;
            Isp = isp;
            //StartStage = startStage;
            Qty = 1;
            // we can't assume the existence in "enginesActiveInStage" means the engine is ... active
            // see IsActive
            QtyActive = 0;
        }
        public List<string> PropellantNames = new List<string>();
    }

    internal class PropellantSummary
    {
        // short name of this resource, e.g. "LiquidFuel"
        public string Name;
        // aggregate mass across all tanks, in tons
        public double Mass;
        // maximum possible mass across all tanks, in tons
        public double Capacity;

        public PropellantSummary(string name, double mass, double capacity)
        {
            Name = name;
            Mass = mass;
            Capacity = capacity;
        }
    }

    internal class UpdateData
    {
        // see KSP.HighLogic.LoadedScene
        public string Scene;
        // true if paused, false otherwise
        public bool? Paused;
        public string BodyName;
        public int? LastStageNum;
        public double DVLastStage = double.NaN;
        public Vessel.Situations Situation; // enum, see https://anatid.github.io/XML-Documentation-for-the-KSP-API/class_vessel.html#acea90b73d9b4523383503ec82f2f63bb
        public double StaticPressure = double.NaN; // for graphing, presumably atm pressure
        public Guid VesselId; // changes on undocking, but gives us clues into the identity of the ship
        public string VesselName; // matches vessel -> mission
        public double Pitch = double.NaN; // part of AttitudeProcessor https://github.com/jrbudda/KerbalEngineer/blob/master/KerbalEngineer/Flight/Readouts/Vessel/AttitudeProcessor.cs
        public double Roll = double.NaN; // see above
        // following aren't in my version of the assembly, maybe they're future changes that didn't get built
        //public float AoA = float.NaN;
        //public float SideSlip = float.NaN;
        public double Heading = double.NaN; // see above
        public double AltitudeTerrain = double.NaN;
        public double AltitudeSeaLevel = double.NaN;

        public double VelocityH = double.NaN;
        public double VelocityV = double.NaN;
        public double VelocityObt = double.NaN;
        public double VelocitySrf = double.NaN;
        public double Acceleration = float.NaN;

        public float TotalMass = float.NaN;
        public double TotalThrust = double.NaN;

        // as calculated by the KSP sim, how long will it take the current stage to execute the burn
        public double BurnDuration = double.NaN;
        // vector magnitude; how much dv for the burn
        public double BurnMagnitude = double.NaN;
        // time of the node, usually the midpoint of the burn
        public double NodeTime = double.NaN;

        public List<PropellantSummary> Propellants = new List<PropellantSummary>();
        public List<EngineSummary> Engines = new List<EngineSummary>();

        static public string JsonLine(string fieldname, string value, bool final = false)
        {
            string retval = $"\"{fieldname}\": {value}";
            if(!final)
            {
                retval += @", ";
            }
            return retval;
        }

        static public string FloatLine(string fieldname, double? val, bool final = false )
        {
            string fval;
            if (! val.HasValue || Double.IsNaN(val.Value) || Double.IsInfinity(val.Value) )
            {
                fval = "null";
            }
            else
            {
                fval = val.Value.ToString("0.###");
            }

            // why do we still get an empty string sometimes? which other value is possible here?!
            if( fval == "")
            {
                fval = "null";
            }
            return JsonLine(fieldname, fval, final);
        }

        static public string IntLine(string fieldname, int? val, bool final = false)
        {
            string fval;
            if (!val.HasValue)
            {
                fval = "null";
            }
            else
            {
                fval = val.Value.ToString("#0");
            }
            return JsonLine(fieldname, fval, final);
        }

        static public string BoolLine(string fieldname, bool ? value, bool final = false)
        {
            string fval;
            if ( ! value.HasValue )
            {
                fval = "null";
            }
            else
            {
                fval = value.Value.ToString().ToLower();
            }
            return JsonLine(fieldname, fval, final);
        }

        static public string StringLine (string fieldname, string ? value, bool final = false)
        {
            string fval;
            if ( value is null || value is "" )
            {
                fval = "\"null\"";
            }
            else
            {
                fval = $"\"{value}\"";
            }
            return JsonLine(fieldname, fval, final);
        }

        public string GetPropellantsJSON()
        {
            string retval = @"[";
            if (Propellants.Count > 0)
            {
                foreach (PropellantSummary propellant in Propellants)
                {
                    retval += "{" +
                        StringLine("name", propellant.Name) +
                        FloatLine("mass", propellant.Mass) +
                        FloatLine("capacity", propellant.Capacity, true) +
                        "}, ";
                }
                // remove final comma
                retval = retval.Remove(retval.Length - 2);
            }
            retval += @"]";
            return retval;
        }

        public string GetEnginesJSON()
        {
            string retval = @"[";
            if (Engines.Count > 0)
            {
                foreach (EngineSummary engine in Engines)
                {
                    retval += "{" +
                        StringLine("name", engine.Name) +
                        FloatLine("thrust", engine.Thrust) + // TODO: hide when engine is inactive; KSP reports theoretical max
                        FloatLine("isp", engine.Isp) + // TODO: hide when engine is inactive; KSP reports theoretical max
                        IntLine("qty", engine.Qty) + 
                        IntLine("qtyActive", engine.QtyActive) +
                        //IntLine("startStage", engine.StartStage) +
                        "\"propellants\": [";

                    foreach (String propellantName in engine.PropellantNames)
                    {
                        retval += $"\"{propellantName}\", ";
                    }
                    // remove comma after final propellant name
                    retval = retval.Remove(retval.Length - 2);
                    retval += "]}, ";
                }
                // remove comma after final engine
                retval = retval.Remove(retval.Length - 2);
            }
            retval += @"]";
            return retval;
        }
        

        // we prefer roll-your-own JSON serialization over dependency hell;
        // couldn't find an easy way to get system.text.Json and especially
        // system.ValueTuple over to the KSP environment
        public string JSON ()
        { 
            return @"{" +
                // game state and envelope info
                StringLine("irl_time", DateTime.UtcNow.ToString("o")) +
                FloatLine("in_game_time", Planetarium.GetUniversalTime()) +
                StringLine("scene", Scene) +
                BoolLine("paused", Paused) +

                // matcher -> mission info
                StringLine("soi_name", BodyName) +
                StringLine("vessel_id", VesselId.ToString()) +
                StringLine("vessel_name", VesselName) +
                StringLine("situation", Situation.ToString()) +

                // vessel stats
                IntLine("last_stage_num", LastStageNum) + 
                FloatLine("dv_last_stage", DVLastStage) +
                FloatLine("total_mass", TotalMass) +
                FloatLine("total_thrust", TotalThrust) + 
                FloatLine("acceleration", Acceleration) + 

                // atitude
                FloatLine("pitch", Pitch) +
                FloatLine("roll", Roll) +
                FloatLine("heading", Heading) +

                // altitude
                FloatLine("static_pressure", StaticPressure) +
                FloatLine("altitude_sea_level", AltitudeSeaLevel) +
                FloatLine("altitude_terrain", AltitudeTerrain) +
                FloatLine("velocity_h", VelocityH) +
                FloatLine("velocity_v", VelocityV) +
                FloatLine("velocity_obt", VelocityObt) +
                FloatLine("velocity_srf", VelocitySrf) +

                // nodes
                FloatLine("node_duration", BurnDuration) +
                FloatLine("node_time", NodeTime) +
                FloatLine("node_magnitude", BurnMagnitude) +

                // propellants
                "\"propellants\": " + GetPropellantsJSON() + ", " +

                // engines
                "\"engines\": " + GetEnginesJSON()  +

                // end
                @"}";
        }
    }

    internal class UpdateEnvelope
    {
        public DateTime Date;
        public string UpdateJSON;
    }


    internal class TelemetryUpdater
    {
        // when did we last update the game data in shared memory?
        public static DateTime LastSharedMemWrite;
        // how long, in ms, between updates to game data for reading by HTTP thread?
        public static TimeSpan GameDataInterval;
        // how long, in ms, between HTTP POSTs to the backend?
        public static TimeSpan HTTPSendInterval;
        // shared memory, written by the game / plugin, read by the HTTP thread
        public static MemoryMappedFile MemMap;
        // http endpoint address for the backend app interpreting the data. See "kspoverlay"
        public static string Endpoint;
        // thread to read shared memory and send HTTP posts to backend
        // warn if we take longer than this amount of time, in ms
        public static TimeSpan SlowThresh;
        public Thread HttpThread;

        public TelemetryUpdater()
        {
            // find configuration
            string configPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".kspoverlayupdater.ini");

            FileIniDataParser configParser = new();
            IniData configData = configParser.ReadFile(configPath);
            GameDataInterval = TimeSpan.FromMilliseconds(Int32.Parse(configData["KSPOverlayUpdater"]["GameDataInterval"]));
            HTTPSendInterval = TimeSpan.FromMilliseconds(Int32.Parse(configData["KSPOverlayUpdater"]["HTTPSendInterval"]));
            Endpoint = configData["KSPOverlayUpdater"]["Endpoint"];
            SlowThresh = TimeSpan.FromMilliseconds(Int32.Parse(configData["KSPOverlayUpdater"]["SlowThresh"]));
            if (Endpoint is null)
            {
                throw new Exception("'Endpoint' configuration is invalid");
            }

            MemMap = MemoryMappedFile.CreateOrOpen("KSPLiveUpdates", 1024 * 512); // 512k max

            // create the background thread but do not start it
            HttpThread = new Thread(httpSendLoop);
            HttpThread.Priority = System.Threading.ThreadPriority.BelowNormal;
            HttpThread.IsBackground = true;
        }

        // query all fuel tanks in the vehicle for this resource capacity
        // TODO: cache? probably not worth it
        static public PropellantSummary MakePropellantSummary(int resourceId)
        {
            double current = 0;
            double capacity = 0;
            foreach(Part part in FlightGlobals.ActiveVessel.parts)
            {
                foreach(PartResource partResource in part.Resources)
                {
                    // assuming flowstate is the green / red toggle and that true means it's being used
                    if(partResource.info.id == resourceId) // TODO  && partResource.flowState)
                    {
                        current += partResource.amount;
                        capacity += partResource.maxAmount;
                    }
                }
            }

            PartResourceDefinition resDef = PartResourceLibrary.Instance.GetDefinition(resourceId);
            //UnityEngine.Debug.Log($"KSPLiveUpdates MEM propellant {resDef.name} current {current} density {resDef.density} cap {capacity}");

            PropellantSummary propellantSummary = new PropellantSummary(
                resDef.name,
                current * resDef.density, // density is in metric tonnes
                current / capacity);

            return propellantSummary;
        }

        private bool IsActive(DeltaVEngineInfo dvEngineInfo)
        {
            foreach (var modEng in dvEngineInfo.partInfo.engines)
            {


                // ModuleEngines probably contains extra elements for multi-modal engines
                if (modEng.EngineIgnited && modEng.currentThrottle > 0 && modEng.isOperational )
                {
                    return true;
                }
            }
            return false;
        }

        private void DebugDump(DeltaVEngineInfo dvEngineInfo)
        {
            // TODO: look into part.fields (basefieldslist)?

            UnityEngine.Debug.Log("kspliveupdates: +++ flightId: " + dvEngineInfo.partInfo.part.flightID);
            UnityEngine.Debug.Log("kspliveupdates:     craftId: " + dvEngineInfo.partInfo.part.craftID);
            UnityEngine.Debug.Log("kspliveupdates:     name: " + dvEngineInfo.partInfo.part.name);
            UnityEngine.Debug.Log("kspliveupdates:     deprived: " + dvEngineInfo.deprived);
            foreach (var modEng in dvEngineInfo.partInfo.engines)
            {
                UnityEngine.Debug.Log("kspliveupdates:     modEng +++ engineID: " + modEng.engineID);
                UnityEngine.Debug.Log("kspliveupdates:     modEng     EngineIgnited: " + modEng.EngineIgnited);
                UnityEngine.Debug.Log("kspliveupdates:     modEng     currentThrottle: " + modEng.currentThrottle);
                UnityEngine.Debug.Log("kspliveupdates:     modEng     isOperational: " + modEng.isOperational);
                UnityEngine.Debug.Log("kspliveupdates:     modEng     isEnabled: " + modEng.isEnabled);
            }
        }

        /* moved to a separate method to allow for early exits in case of errors */
        private void populateUpdateDataEngines(UpdateData updateData)
        {
            var vessel = FlightGlobals.ActiveVessel;
            // simulation processor from KER
            // TODO: replace with stats from native game
            // promising candidates: DeltaVEngineStageSet.get_OperatingStageInfo, get_WorkingStageInfo, DeltaVGlobals.DeltaVAppValues
            //if (DeltaVGlobals.ready)
            //{
            //    foreach(var infoLine in DeltaVGlobals.DeltaVAppValues.infoLines)
            //    {
            //        UnityEngine.Debug.Log("kspliveupdates deltav infoline name " + infoLine.name 
            //            + " infovalue " + infoLine.infoValue + " displayAppName " + infoLine.displayAppName
            //            + " displayStageName " + infoLine.displayStageName + "  toString " + infoLine.ToString());
            //    }
            //}
            if (!vessel.VesselDeltaV.IsReady)
            {
                UnityEngine.Debug.Log("kspliveupdates VesselDeltaV.IsReady was false, skipping");
                return;
            }
            //UnityEngine.Debug.Log("kspliveupdates Vessel.VesselDeltaV.TotalDeltaVActual " + vessel.VesselDeltaV.TotalDeltaVActual);

            DeltaVStageInfo stageInfo;
            try
            {
                // stages are reverse ordered, e.g. vessel.currentStage is always N or N-1,
                // but that same stage here has index 0
                stageInfo = vessel.VesselDeltaV.OperatingStageInfo[0];
            }
            catch (Exception)
            {
                UnityEngine.Debug.Log("kspliveupdates could not get current stageInfo");
                return;
            }

            updateData.DVLastStage = stageInfo.deltaVActual;
            updateData.TotalThrust = stageInfo.thrustActual;

#if DEBUG
            UnityEngine.Debug.Log("kspliveupdates: stageInfo.enginesActiveInStage Count " + stageInfo.enginesActiveInStage.Count);
#endif 
            // these all seem to not provide useful alternatives:
            // stageInfo.enginesInStage.Count
            // stageInfo.PartsActiveInStage()
            // stageInfo.parts.Count

            // enginesActiveInStage groups together all types
            // we need to group occurrences
            foreach (var engineInfo in stageInfo.enginesActiveInStage)
            {
                // an EngineInfo is a group of engines of the same type
                // we need to do some groveling in sub-groups to determine quantities

                // implementation note:
                // this is a really poor substitute for listcomp / filter / map-reduce
                // but im not gonna learn how that works in C#

#if DEBUG
                DebugDump(engineInfo);
#endif

                var part = engineInfo.partInfo.part;
                bool found = false;
                foreach(var iESum in updateData.Engines)
                {
                    if (iESum.ID == part.name)
                    {
                        // we have already added this engine; just increment quantity
                        iESum.Qty += 1;
                        if( IsActive(engineInfo))
                        {
                            iESum.QtyActive += 1;
                        }
                        // quantities incremented, nothing more to do
                        found = true;
                        break;
                    }
                }
                if(found)
                {
                    // done with this engineInfo; move to next enginesActiveInStage
                    continue;
                }

                // we haven't yet added an EngineSummary, create a new one
                var eSum = new EngineSummary(
                    part.name,
                    part.partInfo.title.Replace("\"", "\\\""), // name, escaped
                    engineInfo.thrustActual, // stageInfo.vectoredThrustActual is for the entire stage
                    engineInfo.ispActual);
                if( IsActive(engineInfo))
                {
                    // KSP includes engines that aren't firing into "enginesActiveInStage" sometimes
                    eSum.QtyActive += 1;
                }
                foreach (var prop in engineInfo.propellantInfo)
                {
                    // add propellantName to the EngineSummary
                    eSum.PropellantNames.Add(prop.propellant.name);

                    // try to add Propellant info to the global PropellantSummary
                    // first, see if we've already added it
                    bool foundPropSum = false;
                    foreach (PropellantSummary iPropSum in updateData.Propellants)
                    {
                        if (prop.propellant.name == iPropSum.Name)
                        {
                            foundPropSum = true;
                            break;
                        }
                    }

                    if (foundPropSum)
                    {
                        // we've already recorded this propellant in the global list
                        continue;
                    }

                    // finally, add the PropellantSummary
                    //updateData.Propellants.Add(MakePropellantSummary(propellant.id)); // TODO remove this method
                    PartResourceDefinition resDef = PartResourceLibrary.Instance.GetDefinition(prop.propellant.id);
                    var propAvailMass = prop.amountAvailable * resDef.density;
                    var propCapacityMass = prop.propellant.totalResourceCapacity * resDef.density;
                    var propellantSummary = new PropellantSummary(
                        prop.propellant.name,
                        propAvailMass,
                        propCapacityMass);
                    updateData.Propellants.Add(propellantSummary);

                }
                updateData.Engines.Add(eSum);
                
            }
        }

        public UpdateData GetUpdateData()
        {
            /* about integrating with KER
             * if the flight scene is loaded and the KER windows don't show the stat (or something close to it)
             * then KER can report 0 or similar. We pass this data along happily not knowing the difference.
             * Clicking "edit" and adding in that "readout" causes the value to populate.
             * A lot of KER calcs are simple; when possible, prefer to duplicate their logic to avoid
             * this problem.
             */

            if (FlightGlobals.ActiveVessel == null)
            {
                throw new Exception(@"KSPLiveTelemetry ERROR: no FlightGlobals.ActiveVessel!");
            }
            var vessel = FlightGlobals.ActiveVessel;

            var updateData = new UpdateData();
            // game scene and paused/not
            updateData.Scene = HighLogic.LoadedScene.ToString();
            updateData.Paused = (Time.timeScale == 0);

            if (vessel.mainBody == null)
            {
                updateData.BodyName = "N/A";
            }
            else
            {
                updateData.BodyName = vessel.mainBody.bodyDisplayName.LocalizeRemoveGender();
            }

#if DEBUG
            // command part names
            foreach(var part in vessel.FindPartModulesImplementing<ModuleCommand>())
            {
                UnityEngine.Debug.Log("kspliveupdates cmdpart +++ ActiveControlPointName " + part.ActiveControlPointName);
                UnityEngine.Debug.Log("kspliveupdates             defaultControlPointDisplayName " + part.defaultControlPointDisplayName);
                UnityEngine.Debug.Log("kspliveupdates             moduleName " + part.moduleName);
            }
#endif

            // vessel stuff
            updateData.LastStageNum = vessel.currentStage;
            updateData.Situation = vessel.situation;
            updateData.StaticPressure = vessel.staticPressurekPa;
            updateData.VesselName = vessel.vesselName;
            updateData.VesselId = vessel.id;
            updateData.TotalMass = vessel.GetTotalMass();


            // see https://github.com/jrbudda/KerbalEngineer/blob/master/KerbalEngineer/Flight/Readouts/Vessel/Acceleration.cs
            // this can be different than sum of engine's thrusts, because of vectors
            updateData.Acceleration = SimulationProcessor.LastStage.totalMass > 0 ? SimulationProcessor.LastStage.actualThrust / SimulationProcessor.LastStage.totalMass : 0;
            updateData.DVLastStage = SimulationProcessor.LastStage.deltaV;
            updateData.TotalThrust = SimulationProcessor.LastStage.actualThrust;

            // attitude stats - see AttitudeProcessor
            // originally 'GetSurfaceRotation'
            // https://github.com/jrbudda/KerbalEngineer/blob/54b8b73890b34a8342737f52e3062efc9fd21cc5/KerbalEngineer/Flight/Readouts/Vessel/AttitudeProcessor.cs#L165
            var centreOfMass = vessel.CoMD;
            var up = (centreOfMass - vessel.mainBody.position).normalized;
            var north = Vector3.ProjectOnPlane((vessel.mainBody.position + vessel.mainBody.transform.up * (float)vessel.mainBody.Radius) - centreOfMass, up).normalized;
            var surfaceRotation = Quaternion.Inverse(Quaternion.Euler(90.0f, 0.0f, 0.0f) * Quaternion.Inverse(vessel.transform.rotation) * Quaternion.LookRotation(north, up));

            // see https://github.com/jrbudda/KerbalEngineer/blob/54b8b73890b34a8342737f52e3062efc9fd21cc5/KerbalEngineer/Flight/Readouts/Vessel/AttitudeProcessor.cs#L119
            updateData.Pitch = surfaceRotation.eulerAngles.x > 180.0f
                ? 360.0f - surfaceRotation.eulerAngles.x
                : -surfaceRotation.eulerAngles.x;
            updateData.Roll = surfaceRotation.eulerAngles.z > 180.0f
                ? 360.0f - surfaceRotation.eulerAngles.z
                : -surfaceRotation.eulerAngles.z;
            updateData.Heading = surfaceRotation.eulerAngles.y;
            //updateData.AoA = AttitudeProcessor.AttackAngle;
            //updateData.SideSlip = AttitudeProcessor.SideslipAngle;

            // altitude stats
            updateData.AltitudeSeaLevel = vessel.altitude;
            updateData.AltitudeTerrain = vessel.heightFromTerrain;

            // velocities
            updateData.VelocityV = vessel.verticalSpeed;
            updateData.VelocityH = vessel.horizontalSrfSpeed;
            updateData.VelocityObt = vessel.obt_speed;
            updateData.VelocitySrf = vessel.srfSpeed;

            // nodes
            // see https://github.com/jrbudda/KerbalEngineer/blob/54b8b73890b34a8342737f52e3062efc9fd21cc5/KerbalEngineer/Flight/Readouts/Orbital/ManoeuvreNode/ManoeuvreProcessor.cs#L121-L127
            // copy info from maneuver node
            if( vessel.patchedConicSolver.maneuverNodes.Count > 0 )
            {
                var node = vessel.patchedConicSolver.maneuverNodes[0];
                var deltaV = node.DeltaV;
                updateData.BurnMagnitude = deltaV.magnitude;
                updateData.NodeTime = node.UT;
                // KER does its own sim, apart from the game, which later grew a counterpart
                // KER's solution: node.GetBurnVector(FlightGlobals.ship_orbit).magnitude
                // updateData.BurnTime = ManoeuvreProcessor.BurnTime;

                // TODO: locate the KSP version of this, which exists somewhere! Bc game knows without mods.
                // let's try KSP.UI.Screens.Flight.NavBallBurnVector
                // according to dnSpy it has 'estimatedBurnTime' and 'startBurnTime'
                NavBallBurnVector burnUi = UnityEngine.Object.FindObjectOfType<NavBallBurnVector>();
                if (burnUi)
                {
                    updateData.BurnDuration = burnUi.estimatedBurnTime;
                }
                else
                {
                    updateData.BurnDuration = 0;
                }
            }

            // delta v, stage info, engines and propellants
            this.populateUpdateDataEngines(updateData);
            
            return updateData;
        }

        // write to shared memory - for access by HTTP sender thread
        // we use the convention of the data being "x" to indicate shutdown
        public void writeShared(String updateData)
        {
            Stopwatch stopwatch = new Stopwatch();
            stopwatch.Start();
            using (var stream = MemMap.CreateViewStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    // TODO check max size limit
                    writer.Write(DateTime.UtcNow.ToBinary());
                    writer.Write(updateData);
                }
            }

            stopwatch.Stop();
            if ( stopwatch.Elapsed > SlowThresh )
            {
                UnityEngine.Debug.Log($"KSPLiveUpdates MEM WARN elapsed time: {stopwatch.ElapsedMilliseconds} ms");
            }
        }

        // read from shared memory - for access by http reporter thread
        public UpdateEnvelope readShared()
        {
            using (var stream = MemMap.CreateViewStream())
            {
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    long date = reader.ReadInt64();
                    string json = reader.ReadString();
                    if (json == "x")
                    {
                        // the plugin wants us to shut down
                        throw new ShutdownRequest();
                    }
                    if ( json == "a")
                    {
                        // there's no data from the game yet
                        throw new AwaitingData();
                    }
                    UpdateEnvelope envelope = new UpdateEnvelope();
                    envelope.Date = DateTime.FromBinary(date);
                    envelope.UpdateJSON = json;
                    return envelope;
                }
            }
        }

        // start background thread for sending http requests to the endpoint
        public void launchHttpThread()
        {
            // flag content for "awaiting data"
            writeShared("a");
            // above avoids leftover shutdown flag in reused shared memory buffer;
            // when reused the http thread reads that and exits on first iteration

            HttpThread.Start();
        }

        public void stopHttpThread()
        {
            // special flag content for the sender thread
            //Debug.Log("KSPLiveTelemetry MEM END");
            writeShared("x");
        }

        // blocking method; sleep and periodically send http updates
        // meant to be called from a separate thread
        public void httpSendLoop()
        {
            DateTime lastHttpSend = DateTime.UtcNow - new TimeSpan(0, 0, 5);
            while (true)
            {
                DateTime now = DateTime.UtcNow;
                if (now - lastHttpSend < HTTPSendInterval)
                {
                    //Debug.Log($"KSPLiveTelemetry {now - lastHttpSend} HTTP WAIT");
                    //Console.WriteLine("...not yet time to send");
                    Thread.Sleep(HTTPSendInterval);
                    continue;
                }

                //Debug.Log($"KSPLiveTelemetry {now - lastHttpSend} HTTP SEND");
                //Console.WriteLine("...sending http request");
                try
                {
                    sendHttpRequest();
                }
                catch (AwaitingData)
                {
                    // Http thread outraced the game in writing data; there's nothing to send
                    // let the sleep and timestamp bump below happen
                }
                catch (ShutdownRequest)
                {
                    // plugin is shutting down, got the request via shared memory, no data to send
                    // does mean that there is a delay of up to pollTime before the background thread exits
                    //Debug.Log($"KSPLiveTelemetry {now - lastHttpSend} HTTP EXIT");
                    return;
                }
                catch (Exception exc)
                {
                   UnityEngine.Debug.Log($"KSPLiveTelemetry HTTP ERROR {exc.Message}");
                }
                lastHttpSend = now;
                Thread.Sleep(HTTPSendInterval);
            }
        }

        // send game data to the configured endpoint
        public void sendHttpRequest()
        {
            // this can throw ShutdownRequest; let that happen before we start setting up a WebRequest
            UpdateEnvelope envelope = readShared();

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(Endpoint);
            request.Method = "POST";
            request.ContentType = "application/json";

            ASCIIEncoding encoding = new ASCIIEncoding();
            byte[] byte1 = encoding.GetBytes(envelope.UpdateJSON);
            request.ContentLength = byte1.Length;

            using Stream newStream = request.GetRequestStream();
            newStream.Write(byte1, 0, byte1.Length);
        }

        // if it's been longer than MinUpdate, write game data to the shared memory buffer
        public void ConditionallyWriteSharedMem()
        {
            // TODO: add timing; if this method takes longer than X, emit a warning to the debug log
            
            DateTime now = DateTime.UtcNow;
            
            if (now - LastSharedMemWrite < GameDataInterval) {
                //Debug.Log($"KSPLiveTelemetry {now - LastSharedMemWrite} MEM WAIT");
                return;
            }


            // bump update time
            LastSharedMemWrite = now;

            try
            {
                //Debug.Log($"KSPLiveTelemetry {now - LastSharedMemWrite} MEM WRITE");
                writeShared(GetUpdateData().JSON());
            }
            catch (Exception exc)
            {
                UnityEngine.Debug.Log($"KSPLiveTelemetry ERROR {exc.Message}");
            }

        }
    }

    [KSPAddon(KSPAddon.Startup.Flight, false)]
    public class KSPLiveUpdatesAddon : MonoBehaviour
    {
        private TelemetryUpdater _updater = new TelemetryUpdater();

        public void Update()
        {
            if (_updater == null)
            {
                throw new Exception("_updater is null!");
            }
            _updater.ConditionallyWriteSharedMem();
        }

        public void Start()
        {
            //Debug.Log("KSPLiveUpdatesAddon->Start");
            _updater.launchHttpThread();
        }

        public void OnDisable()
        {
            //Debug.Log("KSPLiveUpdatesAddon->OnDisable");
            _updater.stopHttpThread();
        }

        //public void OnDestroy()
        //{

        //}
    }
}
