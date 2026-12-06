// Add Pigments.jsx - separates the active image into your pigments (CMYK + any number of extra pigments)
// in a new Multichannel document, one spot channel per pigment plus a Paper channel. See README.md.
//
// Installation: copy the "Add Pigments" folder (AddPigments.exe, this script, README.md) into
// C:\Program Files\Adobe\Adobe Photoshop CS6 (64 Bit)\Presets\Scripts and restart Photoshop.
// It appears in File > Scripts > Add Pigments.
//
// 1. Reads "Spot: Dot Gain N%" from Color Settings (does not change it) and passes it to the program.
// 2. Saves a flattened copy of the active image, RGB 16-bit, to %USERPROFILE%\.addpigments\in.tif
// 3. Starts AddPigments.exe (same folder) and waits for result.txt
// 4. Opens out.psd as a new unsaved document and removes the temporary files.

#target photoshop

/*
<javascriptresource>
<name>Add Pigments</name>
<category>pigments</category>
</javascriptresource>
*/

(function () {
    if (app.documents.length === 0) { alert("Add Pigments: open the RGB image first."); return; }
    var src = app.activeDocument;

    var dir = new Folder("~/.addpigments");
    if (!dir.exists) dir.create();
    var inFile = new File(dir.fsName + "/in.tif");
    var reqFile = new File(dir.fsName + "/request.txt");
    var resFile = new File(dir.fsName + "/result.txt");
    var outFile = new File(dir.fsName + "/out.psd");

    function removeTemp() {
        var all = [inFile, reqFile, resFile, outFile, new File(dir.fsName + "/result.txt.tmp")];
        for (var i = 0; i < all.length; i++) { try { if (all[i].exists) all[i].remove(); } catch (e) {} }
    }
    function readText(f) { f.encoding = "UTF-8"; if (!f.open("r")) return null; var t = f.read(); f.close(); return t; }
    function writeText(f, t) { f.encoding = "UTF-8"; f.lineFeed = "Unix"; f.open("w"); f.write(t); f.close(); }

    // programul: langa script, sau in subfolderul "Add Pigments"
    var here = (new File($.fileName)).parent;
    var exe = new File(here.fsName + "/AddPigments.exe");
    if (!exe.exists) exe = new File(here.fsName + "/Add Pigments/AddPigments.exe");
    if (!exe.exists) { alert("Add Pigments: AddPigments.exe was not found next to the script."); return; }

    // Color Settings: programul calculeaza cum arata Photoshop canalele spot, deci trebuie sa stie
    // "Spot: Dot Gain N%" (Edit > Color Settings). Scriptul nu o schimba; o citeste si o trimite programului.
    var dotGain = -1, workingRGB = "";
    try {
        var cr = new ActionReference();
        cr.putProperty(charIDToTypeID("Prpr"), stringIDToTypeID("colorSettings"));
        cr.putEnumerated(charIDToTypeID("capp"), charIDToTypeID("Ordn"), charIDToTypeID("Trgt"));
        var cs = executeActionGet(cr).getObjectValue(stringIDToTypeID("colorSettings"));
        var spot = cs.getString(stringIDToTypeID("workingSpot"));
        workingRGB = cs.getString(stringIDToTypeID("workingRGB"));
        var m = /^Dot Gain (\d+)%$/.exec(spot);
        if (m) dotGain = parseInt(m[1], 10);
        else {
            alert("Add Pigments: Edit > Color Settings > Working Spaces > Spot is \"" + spot + "\".\n" +
                  "Add Pigments needs one of the standard settings \"Dot Gain 10%\" ... \"Dot Gain 30%\" (\"Dot Gain 20%\" recommended). " +
                  "Please change it and run the script again.");
            return;
        }
    } catch (e) { dotGain = 20; }
    if (workingRGB && workingRGB.indexOf("sRGB") < 0 &&
        !confirm("Add Pigments: your RGB working space is \"" + workingRGB + "\". Add Pigments is calibrated for sRGB; " +
                 "the Multichannel preview may differ a little from the original. Continue?"))
        return;

    removeTemp();

    // copia aplatizata, RGB 16 biti, TIFF necomprimat (originalul ramane neatins)
    var work = src.duplicate("AddPigments-copy", true);
    try {
        if (work.mode != DocumentMode.RGB) work.changeMode(ChangeMode.RGB);
        if (work.bitsPerChannel != BitsPerChannelType.SIXTEEN) work.bitsPerChannel = BitsPerChannelType.SIXTEEN;
        var o = new TiffSaveOptions();
        o.imageCompression = TIFFEncoding.NONE;
        o.byteOrder = ByteOrder.IBM;
        o.layers = false;
        o.alphaChannels = false;
        o.embedColorProfile = false;
        o.annotations = false;
        o.spotColors = false;
        work.saveAs(inFile, o, true);
    } finally {
        work.close(SaveOptions.DONOTSAVECHANGES);
        app.activeDocument = src;
    }

    writeText(reqFile, "ADDPIGMENTS-REQUEST 1\nimage=" + inFile.fsName + "\ndoc=" + src.name + "\ndotgain=" + dotGain + "\nend\n");
    exe.execute();

    // asteptam raspunsul programului (Esc in Photoshop opreste scriptul)
    var result = null;
    var started = new Date().getTime();
    while (new Date().getTime() - started < 2 * 60 * 60 * 1000) {
        $.sleep(300);
        if (!resFile.exists) continue;
        var t = readText(resFile);
        if (!t || t.indexOf("\nend") < 0) continue;
        result = {};
        var lines = t.split(/\r?\n/);
        for (var i = 0; i < lines.length; i++) {
            var eq = lines[i].indexOf("=");
            if (eq > 0) result[lines[i].substring(0, eq)] = lines[i].substring(eq + 1);
        }
        break;
    }

    try {
        if (result && result.status == "ok") {
            var d = app.open(new File(result.psd));
            var base = src.name.replace(/\.[^.]*$/, "");
            // nume: imaginea + pigmentii adaugati peste CMYK (ex. "Poza+Red"), sau "Poza+0" daca nu e niciunul
            var nd = d.duplicate(base + "+" + (result.added || "0"), false);   // document fara fisier: Ctrl+S nu salveaza in folderul temporar
            d.close(SaveOptions.DONOTSAVECHANGES);
            app.activeDocument = nd;
            var oog = parseFloat(result.outofgamut);
            if (oog >= 0.5)
                alert("Add Pigments: " + result.outofgamut + " % of the image is outside what these pigments can print " +
                      "(largest difference " + result.maxerror + " %). Those colors are as close as the pigments allow.");
        } else if (result && result.status == "error") {
            alert("Add Pigments: " + result.message);
        }
    } finally {
        removeTemp();
    }
})();
