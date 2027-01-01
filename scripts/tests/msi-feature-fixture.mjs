// Synthetic compiled rows shared by the table checks and the historical host tests.
const code = '{8F3C1B6A-4D2E-4E91-9C77-2A6B5E1D0C44}';

export function tables(version) {
  const rule = { UpgradeCode: code, Language: '', Remove: '' };
  const data = {
    InstallLevel: '1', _Tables: [{ Name: 'Feature' }],
    Upgrade: [
      { ...rule, VersionMin: '', VersionMax: version, Attributes: '1', ActionProperty: 'WIX_UPGRADE_DETECTED' },
      { ...rule, VersionMin: version, VersionMax: '', Attributes: '2', ActionProperty: 'WIX_DOWNGRADE_DETECTED' },
    ],
    Feature: [{ Feature: 'MainFeature', Feature_Parent: '', Level: '1', Attributes: '24' }],
    Directory: [], Component: [], FeatureComponents: [], File: [],
  };
  function directory(Directory, Directory_Parent, DefaultDir) {
    data.Directory.push({ Directory, Directory_Parent, DefaultDir });
  }
  function component(id, folder, file, feature = 'MainFeature') {
    data.Component.push({ Component: id, Directory_: folder, Condition: '' });
    data.FeatureComponents.push({ Component_: id, Feature_: feature });
    if (file) data.File.push({ Component_: id, FileName: file });
  }
  directory('LocalProgramsFolder', 'LocalAppDataFolder', 'Programs');
  directory('INSTALLDIR', 'LocalProgramsFolder', 'APP|SumaFile-WinUI');
  directory('plugins', 'INSTALLDIR', 'plugins');
  directory('setup', 'plugins', 'setup|.sumafile-setup:source');
  directory('market', 'INSTALLDIR', 'marketplace');
  component('ApplicationShortcut', 'ApplicationProgramsFolder');
  component('InstallDirMemory', 'INSTALLDIR');
  component('host', 'INSTALLDIR', 'SumaFile.exe');
  component('service', 'INSTALLDIR', 'srv.exe|simplefile-service.exe');
  component('catalog', 'plugins', 'bundled.json');
  component('setupCatalog', 'setup', 'bundled.json');
  const choices = ['SevenZip', 'Remote', 'Git', 'TextInspector', 'FileMix'];
  if (version === '0.8.6') choices.push('IntelligentAutoTagger');
  for (const [i, name] of choices.entries()) {
    data.Feature.push({ Feature: name, Feature_Parent: 'MainFeature', Level: i < 3 ? '1' : '2', Attributes: '8' });
    directory(name, i < 3 ? 'plugins' : 'setup', 'id|com.sumafile.' + name.toLowerCase());
    component(name, name, 'plugin.json', name);
    if (i >= 3) component('archive' + name, 'market', 'SumaFile.' + name + '.sfplugin');
  }
  return data;
}
