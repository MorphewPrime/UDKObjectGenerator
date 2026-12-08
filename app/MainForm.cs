using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using UDKObjectGenerator.AlexandriaLibrary;
using UDKObjectGenerator.NameTable;
using UELib;

namespace UDKObjectGenerator
{
    public partial class MainForm : Form
    {
        private Level MainLevel;
        private string rlCookedPCConsoleDir = "";
        private string generatedText = "";
        private string filePath = "";

        public MainForm()
        {
            InitializeComponent();
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            Console.SetOut(new ControlWriter(txtBoxConsole));
            using var streamReader = new StreamReader(AppDomain.CurrentDomain.BaseDirectory + "\\config.cfg");
            rlCookedPCConsoleDir = streamReader.ReadLine();
            streamReader.Close();
        }

        #region Package generation tab
        private void BtnGenerate_Click(object sender, EventArgs e)
        {
            if (!bgWorkerPackageGen.IsBusy)
                bgWorkerPackageGen.RunWorkerAsync();
        }

        private void BgWorkerPackageGen_DoWork(object sender, System.ComponentModel.DoWorkEventArgs e)
        {
            btnGenerate.Text = "Generating ...";
            splitContainer1.Panel1.Enabled = false;

            if (!File.Exists(filePath))
                return;

            var fileName = Path.GetFileNameWithoutExtension(filePath);

            if (fileName == null)
                return;

            var selected = lstBoxTypesToGenerate.SelectedItems.Cast<string>().ToList();
            var finalString = GenerateT3D(filePath, type => selected.Count == 0 || selected.Contains(type),
                                          chckBoxInvisitek.Checked, chckBoxLayers.Checked);

            try
            {
                Console.Write("Reading painted vertex colors ... ");
                finalString = PaintedVertexColors.AddTo(finalString, filePath);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"skipped ({ex.GetType().Name}: {ex.Message})");
            }

            generatedText = finalString;
        }

        // The level objects of an RL map as T3D (what Generate copies, before painted colours are added).
        // Finish map runs it again to know which generated actor came from which RL component.
        private static string GenerateT3D(string path, Func<string, bool> includeType, bool invisitek, bool layers)
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            Console.Write("Loading package ... ");
            var package = UnrealLoader.LoadFullPackage(path, FileAccess.Read);
            Console.WriteLine("Done.");
            var text = new System.Text.StringBuilder("Begin Map\r\n\tBegin Level\r\n");

            foreach (var obj in package.Objects)
            {
                if (obj.ExportTable == null || obj.Name == "None")
                    continue;

                var objTopOuter = obj;

                while (objTopOuter.Outer != null)
                    objTopOuter = objTopOuter.Outer;

                if (objTopOuter.GetClassName() != "World" || !includeType(obj.GetClassName()))
                    continue;

                var nameTable = NameTableFactory.GetNameTable(obj, fileName, invisitek, layers);

                if (nameTable != null)
                    text.Append(nameTable.ProcessString());
            }

            // references to objects named Name_0 come out of UELib as plain Name; write the real names
            var named = NameNumbers.Apply(package, fileName, text.ToString(), out var renamed);
            text.Clear().Append(named);
            if (renamed > 0)
                Console.WriteLine($"References to *_0 objects corrected: {renamed}");

            if (includeType("Lights"))
            {
                // cooked maps keep their lights in a StaticLightCollectionActor (matrices UELib doesn't read): via RLUpkSuite's Core
                try
                {
                    var lights = RlLights.ReadFile(path);
                    text.Append(RlLights.ToT3D(lights));
                    Console.WriteLine($"Lights: {lights.Count} ({string.Join(", ", lights.GroupBy(l => l.ActorClass).Select(g => $"{g.Count()} {g.Key}"))})");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Lights skipped ({ex.GetType().Name}: {ex.Message})");
                }
            }

            if (includeType("Wind"))
            {
                // wind sources sway the foliage (materials read them); standalone actors, read through Core too
                try
                {
                    text.Append(RlLights.WindT3D(path, out var winds));
                    Console.WriteLine($"Wind sources: {winds}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Wind skipped ({ex.GetType().Name}: {ex.Message})");
                }
            }

            text.Append("\tEnd Level\r\n\tBegin Surface\r\n\tEnd Surface\r\nEnd Map");
            return text.ToString();
        }

        private void BgWorkerPackageGen_RunWorkerCompleted(object sender, System.ComponentModel.RunWorkerCompletedEventArgs e)
        {
            Clipboard.SetText(generatedText);
            Console.WriteLine("Objects generation copied to clipboard.");
            btnGenerate.Text = "Generate";
            splitContainer1.Panel1.Enabled = true;
        }

        private void BtnBrowse_Click(object sender, EventArgs e)
        {
            openFileDialog1.ShowDialog();
        }

        private void OpenFileDialog1_FileOk(object sender, System.ComponentModel.CancelEventArgs e)
        {
            filePath = openFileDialog1.FileName;
            lblFileName.Text = Path.GetFileName(openFileDialog1.FileName);
            btnGenerate.Enabled = true;
            btnFinishMap.Enabled = true;
        }
        #endregion

        #region Finish map
        internal const string FinishMapTip =
            "Finish map: put Rocket League's own baked lighting into your map.\r\n\r\n" +
            "RL's maps are lit by a lighting bake (Lightmass). A pasted map has no bake, so in game its trees, mountains\r\n" +
            "and buildings get almost no light, and building lighting in UDK uses the grey dummy materials and looks wrong.\r\n\r\n" +
            "1. Browse to the RL map (.upk) and Generate.\r\n" +
            "2. Paste into UDK and save your map (.udk). Generate includes the map's lights (\"Lights\" in the list).\r\n" +
            "3. Click here and pick that saved map. A finished copy is written next to it; your map is not changed.\r\n\r\n" +
            "The copy gets RL's light maps on every matching mesh, RL's light map textures, RL's light IDs on the\r\n" +
            "matching lights, and the material references UDK dropped at paste time (assets missing from its dummy\r\n" +
            "packages, which show as checkerboards in RL). Leave \"Use invisitek materials\" as it was when you generated.\r\n\r\n" +
            "Load the copy in RL. Don't Build Lighting in it or re-save it in UDK (UDK would drop those references again).";

        private string finishIn = "";
        private string finishOut = "";
        private bool finishInvisitek;

        private void BtnFinishMap_Click(object sender, EventArgs e)
        {
            if (bgWorkerFinish.IsBusy || bgWorkerPackageGen.IsBusy)
                return;
            if (!File.Exists(filePath))
            {
                Console.WriteLine("Finish map: browse to the Rocket League map (.upk) first; its baked lighting is read from there.");
                return;
            }
            openFileDialogMap.Title = "Pick the map you saved in UDK after pasting";
            if (openFileDialogMap.ShowDialog() != DialogResult.OK)
                return;
            var saved = openFileDialogMap.FileName;
            saveFileDialogMap.Title = "Save the finished map as";
            saveFileDialogMap.InitialDirectory = Path.GetDirectoryName(saved);
            saveFileDialogMap.FileName = Path.GetFileNameWithoutExtension(saved) + "_finished.udk";
            if (saveFileDialogMap.ShowDialog() != DialogResult.OK)
                return;
            if (string.Equals(Path.GetFullPath(saved), Path.GetFullPath(saveFileDialogMap.FileName), StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Finish map: pick a different name for the finished copy; the saved map is never overwritten.");
                return;
            }
            finishIn = saved;
            finishOut = saveFileDialogMap.FileName;
            finishInvisitek = chckBoxInvisitek.Checked;                        // restored materials follow the same choice
            btnFinishMap.Text = "Finishing map ...";
            splitContainer1.Panel1.Enabled = false;
            bgWorkerFinish.RunWorkerAsync();
        }

        private void BgWorkerFinish_DoWork(object sender, System.ComponentModel.DoWorkEventArgs e)
        {
            Console.WriteLine($"Finish map: {Path.GetFileName(finishIn)} with {Path.GetFileName(filePath)}'s baked lighting");
            var t3d = GenerateT3D(filePath, _ => true, finishInvisitek, false);
            Console.WriteLine("Reading RL's light maps and writing the finished map ...");
            e.Result = FinishMap.Run(filePath, t3d, finishIn, finishOut);
        }

        private void BgWorkerFinish_RunWorkerCompleted(object sender, System.ComponentModel.RunWorkerCompletedEventArgs e)
        {
            btnFinishMap.Text = "Finish map ...";
            splitContainer1.Panel1.Enabled = true;
            if (e.Error != null)
            {
                Console.WriteLine($"Finish map failed: {e.Error.Message}");
                return;
            }
            var r = (FinishMap.Report)e.Result;
            Console.WriteLine($"Light maps placed: {r.OneD} vertex, {r.TwoD} texture; {r.Textures} light map textures added; " +
                              $"{r.Lights} lights given RL's IDs.");
            Console.WriteLine($"Meshes RL has no light map for: {r.NoRlLightMap}; objects not from this RL map: {r.Unmatched}.");
            if (r.WorldLook.Length > 0)
                Console.WriteLine($"RL's world settings copied: {r.WorldLook}.");
            if (r.Restored > 0)
                Console.WriteLine($"Asset references UDK had dropped (missing from its dummy packages), restored: {r.Restored} " +
                                  $"({string.Join(", ", r.RestoredAssets.Select(a => a.Split('.').Last()))}).");
            if (r.NotPlaced.Count > 0)
                Console.WriteLine($"RL light maps with no matching mesh in your map ({r.NotPlaced.Count}): " +
                                  string.Join(", ", r.NotPlaced.Take(5).Select(p => p.Split('.').Last())) + (r.NotPlaced.Count > 5 ? ", ..." : ""));
            foreach (var w in r.Warnings)
                Console.WriteLine("Note: " + w);
            Console.WriteLine($"Wrote {finishOut}. Load it in RL; don't Build Lighting in it.");
        }
        #endregion

        #region Alexandria library tab
        private void TabControl1_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (tabControl1.SelectedIndex == 1 && string.IsNullOrWhiteSpace(rlCookedPCConsoleDir))
            {
                if (folderBrowserDialogCookedPCConsole.ShowDialog() == DialogResult.OK
                    && !string.IsNullOrWhiteSpace(folderBrowserDialogCookedPCConsole.SelectedPath)
                    && folderBrowserDialogCookedPCConsole.SelectedPath.EndsWith("CookedPCConsole"))
                {
                    rlCookedPCConsoleDir = folderBrowserDialogCookedPCConsole.SelectedPath;
                    using var streamWriter = new StreamWriter(AppDomain.CurrentDomain.BaseDirectory + "\\config.cfg");
                    streamWriter.Write(rlCookedPCConsoleDir);
                    streamWriter.Close();
                }
            }
        }

        private void BtnAlexandriaGenerate_Click(object sender, EventArgs e)
        {
            if (!bgWorkerAlexandriaGen.IsBusy)
                bgWorkerAlexandriaGen.RunWorkerAsync();
        }

        private void BgWorkerAlexandriaGen_DoWork(object sender, System.ComponentModel.DoWorkEventArgs e)
        {
            if (!Directory.Exists(rlCookedPCConsoleDir) || !File.Exists($"{rlCookedPCConsoleDir}\\AkAudio.upk"))
            {
                Console.WriteLine("Could not find or invalid CookedPCConsole directory.");
                return;
            }

            if (lstBoxPackagesToGenerate.SelectedItems.Count <= 0)
                return;

            splitContainer1.Panel1.Enabled = false;
            Console.WriteLine("Starting serialization.");
            btnAlexandriaGenerate.Text = "Generating ...";
            MainLevel = new Level(lstBoxPackagesToGenerate.SelectedItems.Cast<string>().ToList());
            MainLevel.Serialize();
        }

        private void BgWorkerAlexandriaGen_RunWorkerCompleted(object sender, System.ComponentModel.RunWorkerCompletedEventArgs e)
        {
            Console.WriteLine("Serialize done.");
            btnAlexandriaGenerate.Text = "Generate";
            btnGetLevelCode.Enabled = true;
            btnGetKismetCode.Enabled = true;
            splitContainer1.Panel1.Enabled = true;
        }

        private void BtnGetLevelCode_Click(object sender, EventArgs e)
        {
            if (MainLevel != null)
                Clipboard.SetText(MainLevel.MapData);
        }

        private void BtnGetKismetCode_Click(object sender, EventArgs e)
        {
            if (MainLevel != null)
                Clipboard.SetText(MainLevel.Kismet);
        }
        #endregion

        private void TxtBoxConsole_TextChanged(object sender, EventArgs e)
        {
            txtBoxConsole.SelectionStart = txtBoxConsole.Text.Length;
            txtBoxConsole.ScrollToCaret();
        }
    }
}
