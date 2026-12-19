namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// このパッケージのメニュー項目。全項目を Tools/Hidano/MissingReferenceFinder/ 配下にまとめる。
    /// Priority は 11 以上離れると区切り線が入るため、機能ごとに 100 単位でグループ分けしている。
    /// </summary>
    internal static class MenuPaths
    {
        private const string Root = "Tools/Hidano/MissingReferenceFinder/";

        public const string OpenWindow = Root + "Open Window";
        public const int OpenWindowPriority = 0;

        public const string BuildCheckToggle = Root + "Check Missing References On Build";
        public const int BuildCheckTogglePriority = 100;

        public const string BuildCheckRun = Root + "Run Pre-Build Missing Reference Check";
        public const int BuildCheckRunPriority = 101;

        public const string ProjectCheckRun = Root + "Check All Scenes And Prefabs In Project";
        public const int ProjectCheckRunPriority = 102;

        public const string MaterialRepairRun = Root + "Repair Hidden Material Texture References";
        public const int MaterialRepairRunPriority = 103;

        public const string TimelineBindingToggle = Root + "Fill Timeline Binding Entries On Save";
        public const int TimelineBindingTogglePriority = 200;

        public const string TimelineBindingRun = Root + "Fill Timeline Binding Entries In All Prefabs";
        public const int TimelineBindingRunPriority = 201;
    }
}
