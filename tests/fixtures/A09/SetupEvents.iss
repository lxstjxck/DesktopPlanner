<event('InitializeSetup')>
function A09InitializeSetup: Boolean;
var Root: String;
begin
  Root := GetEnv('DESKTOPPLANNER_A09_FIXTURE');
  Result := (Root <> '') and FileExists(AddBackslash(Root) + 'isolated-windows');
end;

<event('PrepareToInstall')>
function A09PrepareToInstall(var NeedsRestart: Boolean): String;
var Root, HoldFile, Flags: String;
    Attempts, I: Integer;
begin
  Result := '';
  if IsManualSetup then Exit;

  Root := AddBackslash(GetEnv('DESKTOPPLANNER_A09_FIXTURE'));
  if FileExists(Root + 'a09-auto') then
  begin
    Flags := '';
    for I := 1 to ParamCount do
      if (CompareText(ParamStr(I), '/VERYSILENT') = 0) or (CompareText(ParamStr(I), '/NORESTART') = 0) then
        Flags := Flags + ParamStr(I) + ' ';
    SaveStringToFile(Root + 'a09-attempts', Flags + #13#10, True);
  end;
  if FileExists(Root + 'a09-fail') then
  begin
    Log('A09: rejecting the installation on request.');
    Result := 'A09: intentional setup failure.';
    Exit;
  end;

  HoldFile := Root + 'a09-hold';
  if not FileExists(HoldFile) then Exit;

  Log('A09: waiting for the hold file to be removed.');
  if not SaveStringToFile(Root + 'a09-setup-waiting', 'ready', False) then
  begin
    Result := 'A09: could not record the waiting state.';
    Exit;
  end;
  Attempts := 0;
  while FileExists(HoldFile) and (Attempts < 300) do
  begin
    Sleep(1000);
    Attempts := Attempts + 1;
  end;
  DeleteFile(Root + 'a09-setup-waiting');
  if FileExists(HoldFile) then
    Result := 'A09: test hold timed out.';
end;
